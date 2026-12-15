# Estimate a lantern's burn time

[Wick](../Wick/WickMod.cs) accepts 1–90 portions and returns five seconds per portion.
[Camp Lights](CampLightsMod.cs) defines a lantern with a recipe and six portions. It references
[the contract](../contracts/wick.contract.json), so the two mods build separately. Only the host
can supply `Kiln.Blocks`. Keep these experimental packages out of a game installation.

1. Import `wick:api.duration` in [the manifest](../../../../schema/fixtures/libraries/blocks/camp-lights.json)
   and bind `Wick.Api.Duration` in `OnLoad`.
2. In the block compiler, use `context.PlanQuery("light", [torch], Wick.Api.Duration, lamp.Portions)`.
   This freezes the query as part of the plan's input. The compiler has no live binding.
3. In a server tick, call `Blocks.Query(lampHandle, durationBinding, Context.Libraries.World)`.
   Check `Succeeded` before reading `Value`. An unapplied lantern or one waiting on replay
   reports `Pending`. A retired supplier invalidates the result, even if the item remains.
4. A successful estimate is valid for that use. Wick schedules a confirmation on the next tick.
   Changing the content generation before that tick cancels the confirmation. Wait for the
   next application before asking again.

The first fixture supports a single authority query over 32-bit integers and at most 32
applied plans including the root and all resolved inputs. A dependency without a verifiable
application generation leaves the query unavailable. Passing a binding from a different load,
a different operation or a different consumer cannot substitute for the required call.

## Run the fixture

From the repository root, run [products.sh](../../../../managed/tests/LibraryFixtures/products.sh)
in an isolated runner with the .NET SDK and Python 3. Supply a new absolute directory for the
two archives. The script compares Wick's generated API and contract, checks installation
refusals and loads the packages on a dedicated and a hosted test server. The normal harness
cannot simulate block application on its own.

Expect `Camp Lights estimated 30 seconds for camp-lights.kind-camp.light`. Check the
application status before comparing generation numbers. A failed replay retains the
last successful generation and withdraws the lamp. The sample logs the refusal once
and makes no further query for that plan. Discard the earlier estimate.

The fixture records a recipe and a torch in memory. It has no game renderer, fuel debit,
save writer or remote player. Reloading the provider together with this content requires
a restart.
