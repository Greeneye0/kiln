# SPDX-License-Identifier: MIT
from lab import seen


def _check(record, name, **expected):
    result = seen.Facts()
    row = seen.one(result, seen.records(record.log(1), "exit-watch"), name)
    if isinstance(row, dict):
        for field, value in expected.items():
            result.same(field, row.get(field, seen.MISSING), value)
    return result


def held(record):
    return _check(record, "ACTIVE", baseline=None, first=0.5, during=3, owner="exit-owner")


def movement(record):
    result = _check(record, "ACTIVE", Clock=True, Speed=3, active=True, AirJumps=3,
                    UpdraftsPerFlight=3, NoLandingRoll=True, PullUpFactor=12,
                    DiveMaxSpeed=55, Factor=1.5, available=True)
    result.same("pitch warning", record.log(1).count("glideSteer.pullUpFactor: x12 is taken as asked"), 1)
    return result


def cleanup(record):
    return _check(record, "AFTER", Ok=True, restored=0.5, ended=True, remaining=0,
                  final=None, finalOwner=None)


def late(record):
    result = _check(record, "AFTER", answer="2 inactive", after=0.5, holder="exit-watch")
    for api in ("Rules.Apply", "Time.SetSpeed"):
        text = f"exit-owner: {api} was called after the mod unloaded, so it did nothing"
        result.same(api, record.log(1).count(text), 1)
    return result
