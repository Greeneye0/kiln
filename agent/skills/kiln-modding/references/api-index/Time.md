# Time (Kiln.Time)

## ClientDayTime `0.2.40` — The game client's day/night clock as of the end of its last client step (`ClientTime.State`).
- `ClientDayTime()`
- `ClientDayTime(double Hours, bool IsDay, double DayStart, double NightStart, TimeSpan DayLength, TimeSpan NightLength, float TimeScale, uint ChangeCounter, ulong Step)`
- `ChangeCounter { get; init; } -> uint` — The client copy's change counter.
- `Clock { get; } -> string` — "HH:mm" of `ClientDayTime.Hours`.
- `DayLength { get; init; } -> TimeSpan` — Real time the day phase lasts (the server's `dayTimeDuration`).
- `DayStart { get; init; } -> double` — Start of the day phase in hours (6 by default).
- `Hours { get; init; } -> double` — Time of day, 0..24: the client clock's own time-of-day field, what the game's HUD shows.
- `IsDay { get; init; } -> bool` — Day phase (`ClientDayTime.DayStart` to `ClientDayTime.NightStart`), as of that step.
- `NightLength { get; init; } -> TimeSpan` — Real time the night phase lasts (the server's `nightTimeDuration`).
- `NightStart { get; init; } -> double` — Start of the night phase in hours (18 by default).
- `Step { get; init; } -> ulong` — The client-world step at whose end it was read.
- `TimeScale { get; init; } -> float` — 1 normally; faster while the server's players sleep (it follows the server).

## ClientTime `0.2.40` — The game client's own day/night clock (service `kiln.time`, capability `ClientTime.Capability`): the time of day the player sees on a client that joined a server, a...
- `static Available { get; } -> bool` — The client's clock is readable now (capability `time.client`), not merely supported by this Kiln.
- `const Capability = "time.client" -> string` — The capability row: the client's clock can be read here (pending without a client world; off on a dedicated server...
- `static State { get; } -> ClientDayTime` — The client's clock now.
- `static TryGetState(out ClientDayTime state) -> bool` — Like `ClientTime.State`, without throwing: false when there is no client clock now (`ClientTime.WhyNot`).
- `static WhyNot() -> string?` — Why there is no client clock now; null when there is one.

## ClientWeather `1.0.0` — The weather where the local player stands, on a game client: one that joined a server (a vanilla one too) or hosts its own world (service `kiln.time`, capability...
- `static Available { get; } -> bool` — The weather here is readable now (capability `time.client_weather`).
- `const Capability = "time.client_weather" -> string` — The capability row: the weather at the local player can be read here (pending without a player in a world and while...
- `static State { get; } -> LocalWeather` — The weather at the local player.
- `static TryGetState(out LocalWeather state) -> bool` — Like `ClientWeather.State`, without throwing: false when there is none now (`ClientWeather.WhyNot`).
- `static WhyNot() -> string?` — Why there is no weather to read now; null when there is.

## CloudDrift `0.2.79` — Where the cloud layer over the whole world drifts and how fast: the game's own numbers (`Time.CloudDrift`).
- `CloudDrift()`
- `CloudDrift(Vector3 Direction, float Speed, float Heading)`
- `Direction { get; init; } -> Vector3` — Unit vector of where the clouds go TO: x east, y 0, z north.
- `Heading { get; init; } -> float` — The same direction as a compass heading in degrees: 0 north (+z), 90 east (+x), below 360.
- `Speed { get; init; } -> float` — Metres per second of the weather's clock (the day/night clock); 10 to 35 in the game's data.

## DayStartedEvent — The day phase began (the clock passed `DayTimeState.DayStart`, also by a set or sleeping).
- `Hours { get; } -> double` — The time of day when Kiln noticed (hours, 0..24; `DayTimeState.Hours`).
- `State { get; } -> DayTimeState` — The clock when Kiln noticed.

## DayTimeState — A snapshot of the server's day/night clock.
- `DayTimeState()`
- `DayTimeState(double Hours, double HoursField, bool IsDay, double DayStart, double NightStart, TimeSpan DayLength, TimeSpan NightLength, float TimeScale, uint ChangeCounter, uint? SyncedCounter, TimeSpan GameTime, TimeSpan EcsTime, bool WeatherAvailable, int WeatherLayers)`
- `ChangeCounter { get; init; } -> uint` — Goes up on every re-anchor; the server re-sends the clock to clients when it moves.
- `Clock { get; } -> string` — "HH:mm" of `DayTimeState.Hours`.
- `DayLength { get; init; } -> TimeSpan` — Real time the day phase lasts (game setting `dayTimeDuration`).
- `DayStart { get; init; } -> double` — Start of the day phase in hours (6 by default).
- `EcsTime { get; init; } -> TimeSpan` — The world's ECS time.
- `GameTime { get; init; } -> TimeSpan` — The day/night cycle clock (one cycle = day + night length).
- `Hours { get; init; } -> double` — Time of day, 0..24, at the current game clock (reflects a set at once).
- `HoursField { get; init; } -> double` — The game's own time-of-day field, updated once per sim step.
- `IsDay { get; init; } -> bool` — Day phase (`DayTimeState.DayStart` to `DayTimeState.NightStart`), as of the last step.
- `NightLength { get; init; } -> TimeSpan` — Real time the night phase lasts (game setting `nightTimeDuration`).
- `NightStart { get; init; } -> double` — Start of the night phase in hours (18 by default).
- `SyncedCounter { get; init; } -> uint?` — The counter the server last sent to clients; null when not observed yet.
- `TimeScale { get; init; } -> float` — 1 normally; the game raises it while players sleep at night.
- `WeatherAvailable { get; init; } -> bool` — Whether `Time.ResetWeather` can work.
- `WeatherLayers { get; init; } -> int` — Number of weather layers (0 = unknown).

## KilnWind `0.2.79` — Kiln's own "how windy is it" at one place (`Time.KilnWindAt`).
- `KilnWind()`
- `KilnWind(float Strength, KilnWindForce Force, Vector3? Direction, float? Heading)`
- `Direction { get; init; } -> Vector3?` — Unit vector of where the wind blows TO: x east, y 0, z north.
- `DisplayName { get; } -> string` — The word for `KilnWind.Force`, in English: "Calm", "Breezy", "Strong" or "Storm".
- `Force { get; init; } -> KilnWindForce` — The word for `Strength`.
- `Heading { get; init; } -> float?` — The same direction as a compass heading in degrees: 0 north (+z), 90 east (+x), below 360.
- `Strength { get; init; } -> float` — 0..1 by the rule under `Time.KilnWindAt`.

## KilnWindForce `0.2.79` — Kiln's word for its own wind number (`KilnWind.Force`).
enum: Calm, Breezy, Strong, Storm

## LocalTimeLease `1.0.0` — A local clock hold.
- `Dispose() -> void` — Release just this request.

## LocalTimeState `1.0.0` — The last client step's clock and the active local request, in hours from midnight.
- `CatchingUp { get; } -> bool` — The display is advancing to the true time after the last hold ended.
- `IsMine { get; } -> bool` — Whether the calling mod holds the newest request.
- `ShownHours { get; } -> double` — The time the game shows here.
- `TrueHours { get; } -> double` — The time the client's clock would show from the server's latest sync without a hold.
- `WantedHours { get; } -> double?` — The newest request, or null during catch-up and when no mod has a hold.

## LocalWeather `1.0.0` — What the game's client shows at the local player (`ClientWeather.State`): four shares of 0 to 1 that add up to 1.
- `LocalWeather()`
- `LocalWeather(float Clear, float Rain, float Snow, float Blizzard, uint Revision)`
- `Blizzard { get; init; } -> float` — How strong a blizzard is here.
- `Clear { get; init; } -> float` — What is left when there is no rain, snow or blizzard.
- `DisplayName { get; } -> string` — `LocalWeather.Kind` in words, to show: "Clear", "Rain", "Snow" or "Blizzard"; never null.
- `Kind { get; } -> PlaceWeatherKind` — The largest of the four (the earlier one in this order when two are equal).
- `Rain { get; init; } -> float` — How much it rains here.
- `Revision { get; init; } -> uint` — Goes up when `LocalWeather.Kind` changes, one of the four moves by 0.01 or more, or the read starts or stops.
- `Snow { get; init; } -> float` — How much it snows here.
- `Strength { get; } -> float` — The share of `LocalWeather.Kind`, 0 to 1.

## NightStartedEvent — The night phase began (see `DayStartedEvent`).
- `Hours { get; } -> double` — The time of day when Kiln noticed (hours, 0..24; `DayTimeState.Hours`).
- `State { get; } -> DayTimeState` — The clock when Kiln noticed.

## PlaceWeather `0.2.79` — The game's weather at one place (`Time.WeatherAt`): the four weights its own fires and wet players ask for, 0..1 each, adding up to 1.
- `PlaceWeather()`
- `PlaceWeather(float Clear, float Rain, float Snow, float Blizzard)`
- `Blizzard { get; init; } -> float` — How much blizzard.
- `Clear { get; init; } -> float` — What is left without rain, snow or blizzard.
- `DisplayName { get; } -> string` — The name of `PlaceWeather.Kind`, in English: "Clear", "Rain", "Snow" or "Blizzard".
- `Kind { get; } -> PlaceWeatherKind` — The weather with the largest weight there (of two equal ones the first in the order clear, rain, snow, blizzard).
- `Rain { get; init; } -> float` — How much rain.
- `Snow { get; init; } -> float` — How much snow.

## PlaceWeatherKind `0.2.79` — One of the game's four weathers (its `WeatherState`).
enum: Clear, Rain, Snow, Blizzard

## Time — The server world's time of day and this screen's local clock (service `kiln.time`).
- `static Available { get; } -> bool` — True when the native service is loaded and usable on this game build (capability `kiln.time`).
- `static CanSetSpeed { get; } -> bool` — True when this build can hold the clock's speed (`Time.SetSpeed`, `Time.SetCycle`; capability `time.speed`).
- `static CloudDrift { get; } -> CloudDrift?` `0.2.79` — The drift of the cloud layer over the whole world: the game's own numbers, a new heading and speed with each cloud...
- `static Cycle { get; } -> TimeCycle` — The day and night cycle as the held speed shows it.
- `static DayLength { get; } -> TimeSpan` — Real time the day phase lasts (game setting `dayTimeDuration`; `DayTimeState.DayLength`).
- `static readonly FastCycle -> TimeSpan` — A whole day and night takes this long in `TimeCycle.Fast`.
- `static FastSpeed(TimeSpan day, TimeSpan night) -> double` — The speed `TimeCycle.Fast` uses for a cycle of `day` + `night`: one cycle in `Time.FastCycle`, at least 2.
- `static Format(double hours) -> string` — "HH:mm" for hours 0..24.
- `static HeldSpeed { get; } -> double?` — The clock speed Kiln holds (0 = stopped, 1 = the game's normal speed), or null when the game decides (1, faster...
- `static IsDay { get; } -> bool` — True in the day phase, as of the last step (`DayTimeState.IsDay`).
- `static KilnWindAt(WorldPosition position) -> KilnWind?` `0.2.79` — Kiln's OWN "how windy is it here".
- `static Local { get; } -> LocalTimeState?` `1.0.0` — The shown and true client clocks, or null without a sample of the current world.
- `static readonly MaxWeatherDuration -> TimeSpan` `0.2.2` — The longest duration `Time.SetWeather` takes (game time).
- `static NightLength { get; } -> TimeSpan` — Real time the night phase lasts (game setting `nightTimeDuration`; `DayTimeState.NightLength`).
- `static OfDay { get; set; } -> double` — Time of day in hours, 0..24 (e.g. 13.5 = 13:30).
- `static OwnSpeed { get; } -> double?` `1.0.0` — The speed the calling mod holds itself (what its `Time.SetSpeed` asked), or null when it holds none.
- `static Ready { get; } -> bool` — True once the server world exists and its clock can be read.
- `static ReleaseAllSpeed() -> void` `1.0.0` — Ends every mod's speed hold, and Kiln's: the game decides the clock's speed again.
- `static ReleaseAllWeather(int? layer = null, bool now = false) -> Task<WeatherResult>` `1.0.0` — Ends every mod's holds on `layer` (null: every layer), and Kiln's, and hands the weather back to the game, for admin...
- `static ReleaseWeather(int? layer = null, bool now = false) -> Task<WeatherResult>` `0.2.2` — Ends the calling mod's own holds on `layer` (null: every layer).
- `static ResetWeather() -> void` — Ends all weather and lets every weather layer pick a new phenomenon on the server's next weather update (in the same...
- `static Set(TimeSpan timeOfDay, TimeSetMode mode = TimeSetMode.Forward) -> void` — Sets the time of day from a clock time (e.g. `TimeSpan.FromHours(7.5)` = 07:30).
- `static Set(double hours, TimeSetMode mode = TimeSetMode.Forward) -> void` — Sets the time of day (hours; wrapped into 0..24).
- `static Set(string text, TimeSetMode mode = TimeSetMode.Forward) -> void` — Sets the time from text: "7", "7.5", "07:30", "19:45", "7:30pm", "noon", "midnight", "dawn", "dusk".
- `static SetCycle(TimeCycle cycle) -> void` — Normal (the game's), Stopped (the sun stands still) or Fast (a whole day and night in about 90 s).
- `static SetLocal(double hour) -> LocalTimeLease?` `1.0.0` — Hold this client's displayed hour from 0 up to but excluding 24.
- `static SetSpeed(double? speed) -> void` — Holds the day/night clock at a speed: 0 stops it (sleeping doesn't move it either), 1 is the game's normal speed...
- `static SetWeather(WeatherPhenomenon phenomenon, TimeSpan? duration = null) -> Task<WeatherResult>` `0.2.2` — Starts one phenomenon of `Time.WeatherPhenomena` (or a layer's "nothing" from `WeatherLayer.Choices`) on its layer.
- `static SetWeather(string phenomenon, TimeSpan? duration = null, int? layer = null) -> Task<WeatherResult>` `0.2.2` — Starts a weather phenomenon by its name, on every layer that has one of that name (`"rain"`: every region's rain...
- `static SpeedHolder { get; } -> string?` `1.0.0` — Whose hold `Time.HeldSpeed` is: the id of the mod ("kiln" when no C# mod is behind it: Kiln's own code, a native...
- `static State { get; } -> DayTimeState` — The current clock state.
- `static TryGetState(out DayTimeState state) -> bool` — Like `Time.State`, without throwing.
- `static TryParse(string? text, out double hours) -> bool` — Parses "7", "7.5", "07:30", "7:30:15", "7pm", "7:30 am", "noon", "midnight", "dawn" (6:00), "dusk" (18:00).
- `static Weather { get; } -> IReadOnlyList<WeatherLayer>` `0.2.2` — Every weather layer: what runs there, until when, whether Kiln holds it, and what it can run.
- `static WeatherAt(WorldPosition position) -> PlaceWeather?` `0.2.79` — The game's own weather at a world position: clear, rain, snow and blizzard weights, as its fires and wet players...
- `static WeatherChoiceAvailable { get; } -> bool` `0.2.2` — True when the weather can be chosen right now: capability `time.weather_choose`, and the server's weather ran at...
- `static WeatherPhenomena { get; } -> IReadOnlyList<WeatherPhenomenon>` `0.2.2` — The game's weather table (the server's `WeatherSystemResource`): every phenomenon with its name, layer, effect...
- `static WindAvailable { get; } -> bool` `0.2.79` — True when this game build can answer `Time.CloudDrift`, `Time.WeatherAt` and `Time.KilnWindAt` (capability `time.wind`).

## TimeCycle — The day and night cycle (`Time.SetCycle`).
enum: Normal, Stopped, Fast

## TimeSetEvent — Code changed the time of day through `Time.Set` (a mod, a command, Kiln.Admin).
- `Before { get; } -> double` — Time of day before (hours; NaN when it could not be read).
- `By { get; } -> string` — Id of the mod whose code set it ("kiln" for Kiln itself).
- `Hours { get; } -> double` — The time set (hours, 0..24).
- `Mode { get; } -> TimeSetMode` — How the clock was moved.

## TimeSetMode — How `Time.Set` moves the clock.
enum: Forward, GameReset

## TimeSpeedChangedEvent `0.2.2` — Code changed the speed Kiln holds the day/night clock at (`Time.SetSpeed`, `Time.SetCycle`).
- `After { get; } -> double?` — The held speed now (null: the game decides again).
- `Before { get; } -> double?` — The held speed before (`Time.HeldSpeed`; null: the game decided).
- `By { get; } -> string` — Id of the mod whose code set it, or whose unload ended its hold ("kiln" for Kiln itself).

## WeatherChangedEvent `0.2.2` — What runs on a weather layer changed: the game rolled the next phenomenon, or Kiln started or released one.
- `After { get; } -> WeatherPhenomenon?` — What runs now.
- `Before { get; } -> WeatherPhenomenon?` — What ran before (null: nothing was set, after a reset).
- `By { get; } -> string?` `1.0.0` — Id of the mod whose call made this change: its choice, its held roll, or the release or reset that had the game roll...
- `ByKiln { get; } -> bool` — Kiln made this change: a mod's choice, a held roll, or the game's roll that a release with `now` or...
- `Held { get; } -> bool` — Kiln holds a choice on the layer now.
- `Layer { get; } -> int` — The layer.

## WeatherEffect `0.2.2` — What a weather phenomenon does besides clouds (the game's `WeatherPhenomenonEffect`).
enum: None, Rain, Blizzard

## WeatherLayer `0.2.2` — One weather layer of the server: what runs there now and what can.
- `WeatherLayer(int Index, Guid Guid, WeatherPhenomenon? Current, bool Held, WeatherPhenomenon? HeldPhenomenon, TimeSpan Remaining, IReadOnlyList<WeatherPhenomenon> Choices)`
- `Choices { get; init; } -> IReadOnlyList<WeatherPhenomenon>` — What the layer's roll can pick: its phenomena and its "nothing".
- `Current { get; init; } -> WeatherPhenomenon?` — What runs now (a layer's "nothing" when nothing does); null right after a reset, until the game rolls.
- `Guid { get; init; } -> Guid` — Its GUID in the game's data.
- `Held { get; init; } -> bool` — Kiln holds a choice here (`Time.SetWeather` without a duration, or a `Gate` hold).
- `HeldBy { get; init; } -> string?` `1.0.0` — Whose hold `WeatherLayer.HeldPhenomenon` is: the id of the mod ("kiln" when no C# mod is behind it), or null when...
- `HeldPhenomenon { get; init; } -> WeatherPhenomenon?` — The held choice.
- `Index { get; init; } -> int` — The layer (0 is the clouds over the whole world on 26430253; the others are regions).
- `OwnHold { get; init; } -> WeatherPhenomenon?` `1.0.0` — What the calling mod holds on this layer itself, or null when it holds nothing here; another mod's newer hold may be...
- `Remaining { get; init; } -> TimeSpan` — Game time until the layer's next roll.

## WeatherPhenomenon `0.2.2` — One phenomenon of the game's weather table (its `WeatherSystemResource`), or a layer's "nothing".
- `WeatherPhenomenon(int Index, string Name, Guid Guid, int Layer, WeatherEffect Effect, float Probability, TimeSpan MinDuration, TimeSpan MaxDuration)`
- `Effect { get; init; } -> WeatherEffect` — Rain or blizzard besides the clouds.
- `Guid { get; init; } -> Guid` — Its GUID in the game's data (empty for "nothing").
- `Index { get; init; } -> int` — Its index in the game's table; -1 for a layer's "nothing".
- `IsNothing { get; } -> bool` — A layer's "nothing": no phenomenon (clear sky there).
- `IsRolled { get; } -> bool` — The game's roll picks it (it lies in a layer's range); only such phenomena can be chosen.
- `Layer { get; init; } -> int` — The layer whose roll picks it; -1 when the game never rolls it (its debug entries, not offered).
- `MaxDuration { get; init; } -> TimeSpan` — The longest.
- `MinDuration { get; init; } -> TimeSpan` — The shortest run the game rolls for it (game time).
- `Name { get; init; } -> string` — The game's name: `clouds_few`, `clouds_medium`, `clouds_overcast`, `clouds_fluffy`, `rain`, `rain_snow` on 26430253...
- `const NothingName = "none" -> string` — The name `Time.SetWeather` takes for a layer's "nothing".
- `Probability { get; init; } -> float` — Its weight in its layer's roll.

## WeatherResult `0.2.2` — What `Time.SetWeather` or `Time.ReleaseWeather` did: `WeatherResult.Ok` when the game ran it on every layer asked; otherwise `WeatherResult.Reason` says why (the...
- `WeatherResult(bool Ok, string? Reason, IReadOnlyList<WeatherLayer> Layers)`
- `Layers { get; init; } -> IReadOnlyList<WeatherLayer>` — The layers asked for, as they are when the result arrives.
- `Ok { get; init; } -> bool` — True when every layer's request ran.
- `Reason { get; init; } -> string?` — Why not; null when `Ok`.
