using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace DataverseFakes.Tests.Transactions
{
    /// <summary>
    /// Tells a test when another caller is actually blocked on a row lock, so "the contender waits" checks do not
    /// mistake a caller that has not started yet for one that is waiting.
    /// </summary>
    internal static class LockWaits
    {
        private static readonly PropertyInfo LockWaiters =
            typeof(XrmFakedContext).GetProperty("LockWaiters", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>Waits until at least <paramref name="count"/> callers wait for a row lock; false on timeout.</summary>
        public static bool UntilBlocked(XrmFakedContext context, int count = 1, int timeoutMs = 20000)
        {
            var elapsed = Stopwatch.StartNew();
            while ((int)LockWaiters.GetValue(context) < count)
            {
                if (elapsed.ElapsedMilliseconds > timeoutMs)
                {
                    return false;
                }
                Thread.Sleep(5);
            }
            return true;
        }
    }
}
