// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Kiln;

// Internal async task for tick-thread work (Water.Run and its helpers). Unlike System.Threading.Tasks.Task:
// - never captures SynchronizationContext (so an unload wake on the tick thread never posts to a paused mod scheduler),
// - never checks AwaitTaskContinuation.IsValidLocationForInlining (which dispatches ConfigureAwait(false) continuations
//   to the thread pool whenever SynchronizationContext.Current is a custom context such as ModSynchronizationContext or
//   TaskRun.TickContext).
// Every continuation runs synchronously on the exact thread that completes the wait (the tick thread).
internal sealed class TickTaskState
{
    private static readonly Action Done = static () => { };
    private Action? _continuation;
    private ExceptionDispatchInfo? _error;

    public bool IsCompleted => ReferenceEquals(Volatile.Read(ref _continuation), Done);

    public void OnCompleted(Action continuation)
    {
        if (Interlocked.CompareExchange(ref _continuation, continuation, null) is not null)
            continuation();
    }

    public void Complete(ExceptionDispatchInfo? error = null)
    {
        _error = error;
        var cont = Interlocked.Exchange(ref _continuation, Done);
        if (cont is not null && !ReferenceEquals(cont, Done)) cont();
    }

    public void GetResult() => _error?.Throw();
}

internal sealed class TickTaskState<T>
{
    private static readonly Action Done = static () => { };
    private Action? _continuation;
    private ExceptionDispatchInfo? _error;
    private T _result = default!;

    public bool IsCompleted => ReferenceEquals(Volatile.Read(ref _continuation), Done);

    public void OnCompleted(Action continuation)
    {
        if (Interlocked.CompareExchange(ref _continuation, continuation, null) is not null)
            continuation();
    }

    public void Complete(T result)
    {
        _result = result;
        var cont = Interlocked.Exchange(ref _continuation, Done);
        if (cont is not null && !ReferenceEquals(cont, Done)) cont();
    }

    public void Complete(ExceptionDispatchInfo error)
    {
        _error = error;
        var cont = Interlocked.Exchange(ref _continuation, Done);
        if (cont is not null && !ReferenceEquals(cont, Done)) cont();
    }

    public T GetResult()
    {
        _error?.Throw();
        return _result;
    }
}

[AsyncMethodBuilder(typeof(TickTaskBuilder))]
internal readonly struct TickTask(TickTaskState? state)
{
    public static TickTask Completed => default;
    public Awaiter GetAwaiter() => new(state);

    public readonly struct Awaiter(TickTaskState? state) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => state is null || state.IsCompleted;
        public void OnCompleted(Action continuation) { if (state is null) continuation(); else state.OnCompleted(continuation); }
        public void UnsafeOnCompleted(Action continuation) { if (state is null) continuation(); else state.OnCompleted(continuation); }
        public void GetResult() => state?.GetResult();
    }
}

[AsyncMethodBuilder(typeof(TickTaskBuilder<>))]
internal readonly struct TickTask<T>
{
    private readonly TickTaskState<T>? _state;
    private readonly T _result;

    public TickTask(TickTaskState<T> state) { _state = state; _result = default!; }
    public TickTask(T result) { _state = null; _result = result; }
    public Awaiter GetAwaiter() => new(_state, _result);

    public readonly struct Awaiter(TickTaskState<T>? state, T result) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => state is null || state.IsCompleted;
        public void OnCompleted(Action continuation) { if (state is null) continuation(); else state.OnCompleted(continuation); }
        public void UnsafeOnCompleted(Action continuation) { if (state is null) continuation(); else state.OnCompleted(continuation); }
        public T GetResult() => state is null ? result : state.GetResult();
    }
}

internal struct TickTaskBuilder
{
    private TickTaskState? _state;
    private Action? _moveNext;

    public static TickTaskBuilder Create() => default;
    public TickTask Task => new(_state);
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => stateMachine.MoveNext();
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }
    public void SetResult() => _state?.Complete();
    public void SetException(Exception exception) => (_state ??= new()).Complete(ExceptionDispatchInfo.Capture(exception));

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        EnsureBoxed(ref stateMachine);
        awaiter.OnCompleted(_moveNext!);
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        EnsureBoxed(ref stateMachine);
        awaiter.UnsafeOnCompleted(_moveNext!);
    }

    private void EnsureBoxed<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
    {
        if (_moveNext is not null) return;
        _state ??= new();
        var box = new StateMachineBox<TStateMachine>();
        _moveNext = box.Run;
        box.Machine = stateMachine;
    }
}

internal struct TickTaskBuilder<T>
{
    private TickTaskState<T>? _state;
    private Action? _moveNext;
    private T _result;

    public static TickTaskBuilder<T> Create() => default;
    public TickTask<T> Task => _state is not null ? new(_state) : new(_result);
    public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine => stateMachine.MoveNext();
    public void SetStateMachine(IAsyncStateMachine stateMachine) { }
    public void SetResult(T result) { if (_state is not null) _state.Complete(result); else _result = result; }
    public void SetException(Exception exception) => (_state ??= new()).Complete(ExceptionDispatchInfo.Capture(exception));

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        EnsureBoxed(ref stateMachine);
        awaiter.OnCompleted(_moveNext!);
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine
    {
        EnsureBoxed(ref stateMachine);
        awaiter.UnsafeOnCompleted(_moveNext!);
    }

    private void EnsureBoxed<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
    {
        if (_moveNext is not null) return;
        _state ??= new();
        var box = new StateMachineBox<TStateMachine>();
        _moveNext = box.Run;
        box.Machine = stateMachine;
    }
}

file sealed class StateMachineBox<TStateMachine> where TStateMachine : IAsyncStateMachine
{
    public TStateMachine Machine = default!;
    public readonly Action Run;
    public StateMachineBox() => Run = Execute;
    private void Execute() => Machine.MoveNext();
}
