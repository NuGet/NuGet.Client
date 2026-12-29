// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NuGet.Build.Tasks.Test
{
    /// <summary>
    /// Simulates a blocked UI thread, to test that restore doesn't deadlock when called from one.
    /// </summary>
    /// <remarks>
    /// In Visual Studio, legacy (non-SDK) projects can run design-time builds on the UI thread. If a target invokes
    /// NuGet's <c>Restore</c> target during one, <c>RestoreTask.Execute</c> blocks the UI thread with <c>.Result</c>.
    /// By default, an <c>await</c> resumes on the UI thread, so restore can't finish while the UI thread waits for
    /// it: a deadlock. <c>.ConfigureAwait(false)</c> lets the <c>await</c> resume on the thread pool instead.
    /// This context never runs posted continuations, so a missing <c>.ConfigureAwait(false)</c> makes
    /// <see cref="RunAsync" /> fail after 30 seconds instead of hanging.
    /// </remarks>
    internal sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        private readonly List<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        private bool _allowContinuations;

        private NonPumpingSynchronizationContext()
        {
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_callbacks)
            {
                if (!_allowContinuations)
                {
                    _callbacks.Add((d, state));
                    return;
                }
            }

            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public static async Task RunAsync(Action action)
        {
            var context = new NonPumpingSynchronizationContext();
            var work = Task.Run(() =>
            {
                SynchronizationContext? previous = Current;
                SetSynchronizationContext(context);
                try
                {
                    action();
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            });

            Task completed = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30)));

            // Release captured continuations only for cleanup, so a regression cannot strand the test runner.
            lock (context._callbacks)
            {
                context._allowContinuations = true;
                foreach ((SendOrPostCallback callback, object? state) in context._callbacks)
                {
                    ThreadPool.QueueUserWorkItem(_ => callback(state));
                }
                context._callbacks.Clear();
            }

            Assert.Same(work, await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30))));
            await work;
            Assert.True(completed == work, "The operation required pumping the caller's synchronization context.");
        }
    }
}
