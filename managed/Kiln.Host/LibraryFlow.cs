// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    // AsyncLocal writes copy the execution context. Keep a derived context for
    // exactly this owner and this immutable caller context. A weak key matters:
    // other AsyncLocals may retain an entire collectible caller assembly.
    internal sealed class OwnerFlow(ModContext owner)
    {
        private sealed class Capture(ModContext target)
        {
            internal ExecutionContext? Result;
            internal void Switch()
            {
                ModAttribution.Enter(target);
                Result = ExecutionContext.Capture();
            }
        }

        private readonly ConditionalWeakTable<ExecutionContext, ExecutionContext> _contexts = new();

        internal ExecutionContext For(ExecutionContext parent)
        {
            if (_contexts.TryGetValue(parent, out var found)) return found;
            return Create(parent);
        }

        private ExecutionContext Create(ExecutionContext parent)
        {
            // Do the first write in a copy too. Writing and then restoring the
            // value in the caller would change its identity on every cache miss.
            var capture = new Capture(owner);
            ExecutionContext.Run(parent, static value => ((Capture)value!).Switch(), capture);
            return _contexts.GetValue(parent, _ => capture.Result!);
        }
    }

    internal interface IOwnedWork { void Run(); }

    // ExecutionContext.Run takes object state. Pass each value request without
    // boxing. Nested callbacks save the old slot on the real stack. Neither an
    // author exception nor a nested call may leave a delegate or payload here.
    internal static class OwnedWork<T> where T : struct, IOwnedWork
    {
        [ThreadStatic] private static T t_work;

        internal static void Invoke(Participant owner, ref T work)
        {
            // AsyncLocal notifications during the switch must see neither
            // the caller's authority nor the outgoing handler's authority.
            using var suspension = new LibraryExecution.Suspension();
            var parent = ExecutionContext.Capture();
            var suppressed = parent is null;
            parent ??= SuppressedParent();
            var context = ReferenceEquals(ModAttribution.FlowedMod, owner.Mod.ModContext) ? parent : owner.Flow.For(parent);
            var previous = t_work;
            t_work = work;
            try
            {
                if (suppressed) ExecutionContext.Run(context, static state =>
                {
                    // Run restores the outer suppressed context even on fault.
                    _ = ExecutionContext.SuppressFlow();
                    t_work.Run();
                }, null);
                else ExecutionContext.Run(context, static _ => t_work.Run(), null);
            }
            finally
            {
                work = t_work;
                t_work = previous;
            }
        }

        private static ExecutionContext SuppressedParent()
        {
            // Capture cannot return a suppressed context. Temporarily lift
            // suppression only for Capture, with no callback or worker in between.
            ExecutionContext.RestoreFlow();
            try { return ExecutionContext.Capture()!; }
            finally { _ = ExecutionContext.SuppressFlow(); }
        }
    }
}
