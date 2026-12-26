// SPDX-License-Identifier: MIT
using System.Diagnostics;

namespace Kiln.Host;

/// <summary>One line for each part of the start that takes over two seconds, so a player's kiln.log shows where the time
/// went. A small set of mods adds no line.</summary>
internal static class StartTimes
{
    internal static TimeSpan Slow = TimeSpan.FromSeconds(2);

    /// <summary>Times from here to the Dispose; <paramref name="what"/> names the part ("start: {what} took 3.4 s").</summary>
    public static Part Measure(Action<LogLevel, string> log, string what) => new(log, what);

    public sealed class Part(Action<LogLevel, string> log, string what) : IDisposable
    {
        private readonly long _from = Stopwatch.GetTimestamp();
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            var took = Stopwatch.GetElapsedTime(_from);
            if (took > Slow) log(LogLevel.Info, FormattableString.Invariant($"start: {what} took {took.TotalSeconds:F1} s"));
        }
    }
}
