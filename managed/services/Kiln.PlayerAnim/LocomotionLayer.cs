// SPDX-License-Identifier: MIT
namespace Kiln;

internal readonly record struct LocomotionStates(uint? Idle, uint? Moving);

internal sealed class LocomotionLayer
{
    private uint? _idleBefore, _movingBefore, _idleWritten, _movingWritten;

    public LocomotionStates Apply(LocomotionStates current, LocomotionStates desired) =>
        new(Step(current.Idle, desired.Idle, ref _idleBefore, ref _idleWritten),
            Step(current.Moving, desired.Moving, ref _movingBefore, ref _movingWritten));

    private static uint? Step(uint? current, uint? desired, ref uint? before, ref uint? written)
    {
        if (written != current) before = current;
        var result = desired ?? (written.HasValue ? before : current);
        written = desired;
        return result;
    }
}
