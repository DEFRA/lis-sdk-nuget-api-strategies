// <copyright file="BoundedLifecycleNotificationDispatcher.cs" company="Defra">
// Copyright (c) Defra. All rights reserved.
// </copyright>

namespace Defra.Livestock.Sdk.Api.Strategies.Operations.Resilience.CircuitBreaker.State;

using System.Threading;

internal sealed class BoundedLifecycleNotificationDispatcher
{
    public const int DefaultCapacity = 16;

    private readonly Lock gate = new();
    private readonly Queue<Notification> notifications = new();
    private readonly Action<Action> invokeNotification;
    private readonly Action? onSaturated;
    private readonly int capacity;
    private bool dispatching;
    private bool saturationReported;
    private bool openingCapacityInUse;
    private int availableCapacity;
    private TaskCompletionSource<bool> capacityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BoundedLifecycleNotificationDispatcher(
        Action<Action> invokeNotification,
        Action? onSaturated = null,
        int capacity = DefaultCapacity)
    {
        if (capacity < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must allow half-open reservations.");
        }

        this.capacity = capacity;
        this.invokeNotification = invokeNotification;
        this.onSaturated = onSaturated;
        availableCapacity = capacity;
    }

    public async Task<Reservation?> ReserveAsync(int count, Task stateChanged, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, capacity);

        while (true)
        {
            Task capacitySignal;

            lock (gate)
            {
                if (stateChanged.IsCompleted)
                {
                    return null;
                }

                if (availableCapacity >= count)
                {
                    availableCapacity -= count;
                    return new Reservation(this, count);
                }

                capacitySignal = capacityChanged.Task;
            }

            ReportSaturation();
            await Task.WhenAny(capacitySignal, stateChanged).WaitAsync(token).ConfigureAwait(false);
        }
    }

    public bool Enqueue(Action notification, Reservation? reservation, bool preferOpeningCapacity)
    {
        lock (gate)
        {
            var usesOpeningCapacity = preferOpeningCapacity && !openingCapacityInUse;

            if (usesOpeningCapacity)
            {
                openingCapacityInUse = true;
            }

            if (!usesOpeningCapacity)
            {
                (reservation ?? throw new InvalidOperationException("Notification capacity was not reserved."))
                    .ConsumeSlot();
            }

            notifications.Enqueue(new Notification(notification, usesOpeningCapacity));

            if (dispatching)
            {
                return false;
            }

            dispatching = true;

            return true;
        }
    }

    public void Dispatch()
    {
        while (true)
        {
            Notification notification;
            lock (gate)
            {
                if (!notifications.TryDequeue(out notification))
                {
                    dispatching = false;

                    return;
                }
            }

            try
            {
                invokeNotification(notification.Callback);
            }
            catch
            {
                // Notification failures must not stop later committed notifications.
            }
            finally
            {
                if (notification.UsesOpeningCapacity)
                {
                    lock (gate)
                    {
                        openingCapacityInUse = false;
                    }
                }
                else
                {
                    ReleaseRegularCapacity(1);
                }
            }
        }
    }

    private void ReportSaturation()
    {
        lock (gate)
        {
            if (saturationReported)
            {
                return;
            }

            saturationReported = true;
        }

        try
        {
            onSaturated?.Invoke();
        }
        catch
        {
            // Diagnostics must not change admission behavior.
        }
    }

    private void ReleaseRegularCapacity(int count)
    {
        if (count == 0)
        {
            return;
        }

        TaskCompletionSource<bool> previous;

        lock (gate)
        {
            availableCapacity += count;

            if (availableCapacity == capacity)
            {
                saturationReported = false;
            }

            previous = capacityChanged;

            capacityChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        previous.TrySetResult(true);
    }

    private readonly record struct Notification(Action Callback, bool UsesOpeningCapacity);

    public sealed class Reservation : IDisposable
    {
        private BoundedLifecycleNotificationDispatcher? dispatcher;
        private int remainingSlots;

        internal Reservation(BoundedLifecycleNotificationDispatcher dispatcher, int remainingSlots)
        {
            this.dispatcher = dispatcher;
            this.remainingSlots = remainingSlots;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref dispatcher, null);
            var slots = remainingSlots;
            remainingSlots = 0;

            owner?.ReleaseRegularCapacity(slots);
        }

        internal void ConsumeSlot()
        {
            if (remainingSlots <= 0)
            {
                throw new InvalidOperationException("No reserved notification capacity remains.");
            }

            remainingSlots--;
        }

        internal Reservation TransferSlot()
        {
            ConsumeSlot();

            return new Reservation(dispatcher!, 1);
        }
    }
}
