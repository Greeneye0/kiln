// SPDX-License-Identifier: MIT
// Lab probe for OfferOptions.Reach / OfferOrigin (skin and joint), Offers.Get, Offers.PickOf, and the 0.75 m press allowance.
// Spawns a stock creature (for skin + joint Reach) and a plain prop beside it (for an unchanged ordinary offer),
// moves the calling bot to exact distances inside Reach, inside Reach+0.75 m, and past Reach+0.75 m, and injects presses.
// Lines: "SETUP|PROBE|DONE|FAILED ...". Judges nothing.
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln;

namespace PromptReachLab;

public sealed class PromptReachLabMod : Mod
{
    private const double SkinReach = 3.0;
    private const double JointReach = 2.8;

    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnLoad() => Commands.Register("pr", ctx =>
    {
        if (!ctx.Source.IsPlayer) { ctx.Reply("for a player"); return; }
        _ = Run(ctx.Source.Player);
        ctx.Reply("started");
    }, CommandPermission.Everyone, "run", "lab: prompt reach probe");

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static ((Vector3 Min, Vector3 Max)? Box, string Info) ReadLocalBox(EntityId entity, string templateName)
    {
        var raw = World.ReadBytes(entity, "Enemy01BehaviorState");
        var tmpl = Content.Templates.Get(templateName);
        string gdStr = "";
        try
        {
            var lo = new Vector3(
                (float)tmpl!.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMin.x").AsDouble,
                (float)tmpl.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMin.y").AsDouble,
                (float)tmpl.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMin.z").AsDouble);
            var hi = new Vector3(
                (float)tmpl.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMax.x").AsDouble,
                (float)tmpl.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMax.y").AsDouble,
                (float)tmpl.Get("Enemy01BehaviorState.defaultLocalBoundingBoxMax.z").AsDouble);
            gdStr = $"gd=({lo.X:0.##},{lo.Y:0.##},{lo.Z:0.##})..({hi.X:0.##},{hi.Y:0.##},{hi.Z:0.##})";
            if (lo != hi && hi.X >= lo.X && hi.Y >= lo.Y && hi.Z >= lo.Z)
                return ((lo, hi), $"raw={raw?.Length},{gdStr}");
        }
        catch (Exception ex) { gdStr = $"gdErr={ex.Message}"; }
        return (null, $"raw={raw?.Length},{gdStr}");
    }

    private static (Vector3 Center, Vector3 Half, Quaternion Rot) WorldBox(EntityTransform frame, Vector3 min, Vector3 max)
    {
        var root = frame.Position.ToVector3();
        var rot = Quaternion.Normalize(frame.Rotation);
        var center = root + Vector3.Transform((min + max) * 0.5f * frame.Scale, rot);
        var half = Vector3.Abs((max - min) * 0.5f * frame.Scale);
        return (center, half, rot);
    }

    private static double BoxDistance(Vector3 feet, Vector3 center, Vector3 half, Quaternion rot)
    {
        var local = Vector3.Transform(feet - center, Quaternion.Conjugate(rot));
        return Vector3.Max(Vector3.Abs(local) - half, Vector3.Zero).Length();
    }

    private static (string Name, AttachmentOffset Offset)? PickLiveSlot(EntityId entity)
    {
        if (Attachments.Capture(EntityRef.Of(entity)) is not { } body) return null;
        var slotEnum = GameTypes.Find("keen::AttachmentSlot");
        if (slotEnum is null) return null;
        (string Name, AttachmentOffset Offset)? fallback = null;
        foreach (var (name, _) in slotEnum.EnumValues)
        {
            if (RideSeats.SlotPlace(body, name) is { } place)
            {
                if (place.Position.Length() > 0.2f) return (name, place);
                fallback ??= (name, place);
            }
        }
        return fallback;
    }

    private static double GroundAt(double x, double refY, double z)
    {
        try
        {
            var g = Queries.GroundBelow(new WorldPosition(x, refY + 8, z), 24);
            if (g.Ok && g.Hit is { } hit) return hit.Position.Y;
        }
        catch (Exception) { /* use refY */ }
        return refY;
    }

    // Choose the horizontal cardinal direction from origin whose ground stays flattest over 1..5 m.
    private static Vector3 FlatDirection(WorldPosition origin)
    {
        Vector3[] dirs = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ];
        var best = Vector3.UnitX;
        var bestScore = double.PositiveInfinity;
        foreach (var dir in dirs)
        {
            var maxDelta = 0.0;
            for (var r = 1.0; r <= 5.0; r += 1.0)
            {
                var y = GroundAt(origin.X + dir.X * r, origin.Y, origin.Z + dir.Z * r);
                maxDelta = Math.Max(maxDelta, Math.Abs(y - origin.Y));
            }
            if (maxDelta < bestScore) { bestScore = maxDelta; best = dir; }
        }
        return best;
    }

    private static void AimAt(int botId, WorldPosition botFeet, Vector3 target)
    {
        var eye = new WorldPosition(botFeet.X, botFeet.Y + 1.7, botFeet.Z);
        double dx = target.X - eye.X, dy = target.Y - eye.Y, dz = target.Z - eye.Z;
        var yaw = Math.Atan2(dx, dz);
        var pitch = Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz));
        LabBots.SetCamera(botId, eye, Quaternion.CreateFromYawPitchRoll((float)yaw, (float)pitch, 0), 0);
    }

    private static uint CurrentOfferId(EntityId target) =>
        Reflected.Component(target, "InteractionOfferRuntime") is { } offer && offer.Get<bool>("isOffered")
            ? offer.Get<uint>("offerId")
            : 0u;

    private async Task<bool> WaitActive(EntityId target, int maxSteps = 90)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (Offers.Status(target) == OfferStatus.Active && CurrentOfferId(target) != 0) return true;
            await Steps(1);
        }
        return Offers.Status(target) == OfferStatus.Active && CurrentOfferId(target) != 0;
    }

    private async Task<(EntityId Entity, string Template, (Vector3 Min, Vector3 Max) Box, string JointName)> SpawnCreature(WorldPosition at)
    {
        string[] templates = ["Enemy_Vukah_Melee", "Enemy_Scavenger_ColdHeights_SnowSabertooth_Tamed"];
        var opts = new SpawnOptions { Flags = SpawnFlags.Transient, Tag = "prompt-reach-lab" };
        var diag = new List<string>();
        foreach (var name in templates)
        {
            if (Content.Templates.Get(name) is null) { diag.Add($"{name}:notemplate"); continue; }
            var e = await Spawn.Entity(name, at, 0, opts);
            try
            {
                var c = Creatures.Of(e);
                c.Faction = Faction.Player;
                c.SpeedFactor = 0f;
            }
            catch (Exception) { /* best-effort freeze */ }
            await Steps(25);
            var (box, info) = ReadLocalBox(e, name);
            var slot = PickLiveSlot(e);
            if (box is { } b && slot is { } s) return (e, name, b, s.Name);
            diag.Add($"{name}:{info},slot={(slot?.Name ?? "null")}");
            Spawn.Destroy(e);
            await Steps(5);
        }
        throw new InvalidOperationException($"no stock creature exposed both Enemy01BehaviorState bounds and a live attachment slot ({string.Join("; ", diag)})");
    }

    private static double Flat(WorldPosition a, WorldPosition b) =>
        double.Hypot(a.X - b.X, a.Z - b.Z);

    private static WorldPosition PickOpenPlace(WorldPosition start)
    {
        var vault = World.Find("PlayerSpawnPoint")
            .Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 0)
            .Select(e => World.Position(e))
            .Where(p => p is not null)
            .Select(p => p!.Value)
            .OrderBy(p => p.X)
            .FirstOrDefault();
        var anchor = vault == default ? start : vault;
        var save = World.Find("PlayerSpawnPoint")
            .Where(e => World.TryRead<byte>(e, "PlayerSpawnPoint", out var k) && k == 1)
            .Select(e => World.Position(e))
            .Where(p => p is not null)
            .Select(p => p!.Value)
            .Where(p => Flat(p, anchor) > 400.0)
            .OrderBy(p => Flat(p, anchor))
            .FirstOrDefault();
        return save == default ? new WorldPosition(3024.25, 903.0, 1548.25) : save with { X = save.X + 12.0 };
    }

    private async Task Run(EntityId bot)
    {
        EntityId creature = EntityId.None;
        try
        {
            var botInfo = LabBots.All().FirstOrDefault(b => b.InGame && b.Entity == bot)
                ?? throw new InvalidOperationException("calling bot not found in LabBots.All()");
            var start = World.Position(bot) ?? throw new InvalidOperationException("bot has no position");
            var openTarget = PickOpenPlace(start);
            await Teleport.To(bot, openTarget, new TeleportOptions { FindGround = true });
            await Steps(90);
            var home = World.Position(bot) ?? openTarget;
            for (var i = 0; i < 120; i++)
            {
                home = World.Position(bot) ?? openTarget;
                var g = Queries.GroundBelow(new WorldPosition(home.X, home.Y + 4.0, home.Z), 16.0);
                if (g.Ok && g.Hit is { } hit) { home = new WorldPosition(home.X, hit.Position.Y, home.Z); break; }
                await Steps(2);
            }
            var dir = FlatDirection(home);

            // Spawn the creature at home.
            var (cEnt, template, localBox, jointName) = await SpawnCreature(home);
            creature = cEnt;
            await Steps(10);

            var accepts = 0;
            Offers.Add(creature, "Touch skin", 0, _ => accepts++,
                new OfferOptions { RangeMeters = 10, Reach = SkinReach, From = OfferOrigin.Skin });
            var getSkin = Offers.Get(creature);

            if (!await WaitActive(creature))
                throw new InvalidOperationException($"skin offer never became active (status={Offers.Status(creature)})");
            await Steps(10);

            var frame0 = World.Transform(creature) ?? throw new InvalidOperationException("creature has no transform");
            var (_, half0, _) = WorldBox(frame0, localBox.Min, localBox.Max);
            var extent = Math.Max(half0.X, half0.Z);

            // ---- 1. Skin Reach probes ----
            await ProbeSkin(botInfo.Id, bot, creature, localBox, dir, "inside", 2.4, () => accepts);
            await ProbeSkin(botInfo.Id, bot, creature, localBox, dir, "margin", 3.35, () => accepts);
            await ProbeSkin(botInfo.Id, bot, creature, localBox, dir, "past", 4.25, () => accepts);

            // ---- 2. Joint Reach probes ----
            Offers.Replace(creature, "Touch joint", 0, _ => accepts++,
                new OfferOptions { RangeMeters = 10, Reach = JointReach, From = OfferOrigin.Joint(jointName) });
            var getJoint = Offers.Get(creature);
            await Steps(15);
            if (!await WaitActive(creature))
                throw new InvalidOperationException($"joint offer never became active (status={Offers.Status(creature)})");
            await Steps(10);

            await ProbeJoint(botInfo.Id, bot, creature, jointName, dir, "inside", 2.2, () => accepts);
            await ProbeJoint(botInfo.Id, bot, creature, jointName, dir, "margin", 3.15, () => accepts);
            await ProbeJoint(botInfo.Id, bot, creature, jointName, dir, "past", 4.05, () => accepts);

            // ---- 3. Ordinary prompt on the same creature (Reach = null, RangeMeters = 4) ----
            var propAccepts = 0;
            Offers.Replace(creature, "Touch ordinary", 0, _ => propAccepts++,
                new OfferOptions { RangeMeters = 4 });
            var getOrdinary = Offers.Get(creature);
            await Steps(15);

            Say("SETUP", new JsonObject
            {
                ["template"] = template,
                ["box_valid"] = true,
                ["skin_extent"] = Math.Round(extent, 3),
                ["joint_name"] = jointName,
                ["get_skin_reach"] = getSkin?.Reach,
                ["get_skin_from"] = getSkin?.From.JointName,
                ["get_joint_reach"] = getJoint?.Reach,
                ["get_joint_from"] = getJoint?.From.JointName,
                ["get_ordinary_reach"] = getOrdinary?.Reach,
            });

            var cPos = World.Position(creature) ?? home;
            await Teleport.To(bot, new WorldPosition(cPos.X + dir.X * 0.9, cPos.Y, cPos.Z + dir.Z * 0.9),
                new TeleportOptions { FindGround = false });
            await Steps(20);
            if (!await WaitActive(creature))
                throw new InvalidOperationException($"ordinary offer never became active (status={Offers.Status(creature)})");

            await ProbeOrdinary(botInfo.Id, bot, creature, dir, "near", 0.9, () => propAccepts);
            await ProbeOrdinary(botInfo.Id, bot, creature, dir, "mid", 2.4, () => propAccepts);

            Log.Info("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new JsonObject { ["why"] = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}" });
        }
        finally
        {
            if (!creature.IsNone && World.Exists(creature)) { Offers.Remove(creature); Spawn.Destroy(creature); }
        }
    }

    private async Task ProbeSkin(int botId, EntityId bot, EntityId creature, (Vector3 Min, Vector3 Max) localBox,
        Vector3 dir, string label, double wantSurfaceDist, Func<int> readAccepts)
    {
        var frame = World.Transform(creature) ?? throw new InvalidOperationException("creature vanished");
        var (center, half, rot) = WorldBox(frame, localBox.Min, localBox.Max);
        // Estimate horizontal radial half-extent along dir, then solve for exact feet placement so BoxDistance == wantSurfaceDist.
        var localDir = Vector3.Transform(dir, Quaternion.Conjugate(rot));
        var boxHalfAlong = Math.Abs(localDir.X) * half.X + Math.Abs(localDir.Z) * half.Z;
        var yRef = frame.Position.Y;
        var horiz = boxHalfAlong + wantSurfaceDist;
        var yGround = GroundAt(center.X + dir.X * horiz, yRef, center.Z + dir.Z * horiz);
        // Refine horiz once if vertical delta between feet and box bottom/top contributes to 3D distance.
        var clampedDy = Math.Max(0.0, Math.Abs(yGround - center.Y) - half.Y);
        if (clampedDy < wantSurfaceDist - 0.2)
            horiz = boxHalfAlong + Math.Sqrt(wantSurfaceDist * wantSurfaceDist - clampedDy * clampedDy);
        var place = new WorldPosition(center.X + dir.X * horiz, GroundAt(center.X + dir.X * horiz, yRef, center.Z + dir.Z * horiz), center.Z + dir.Z * horiz);
        await Teleport.To(bot, place, new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(bot) ?? place;
        AimAt(botId, feet, center);
        await Steps(15);

        frame = World.Transform(creature) ?? frame;
        (center, half, rot) = WorldBox(frame, localBox.Min, localBox.Max);
        feet = World.Position(bot) ?? feet;
        var actual = BoxDistance(feet.ToVector3(), center, half, rot);
        var picked = Offers.PickOf(bot) == creature;

        var before = readAccepts();
        var offerId = CurrentOfferId(creature);
        if (offerId != 0) Gameplay.Inject.Interact(bot, creature, offerId);
        await Steps(15);
        var accepted = readAccepts() > before;

        Say("PROBE", new JsonObject
        {
            ["mode"] = "skin",
            ["case"] = label,
            ["actual_dist"] = Math.Round(actual, 3),
            ["picked"] = picked,
            ["accepted"] = accepted,
            ["offer_id"] = offerId,
        });
    }

    private async Task ProbeJoint(int botId, EntityId bot, EntityId creature, string jointName,
        Vector3 dir, string label, double wantDist, Func<int> readAccepts)
    {
        var frame = World.Transform(creature) ?? throw new InvalidOperationException("creature vanished");
        var body = Attachments.Capture(EntityRef.Of(creature))
            ?? throw new InvalidOperationException("creature cannot be captured for slot read");
        var slot = RideSeats.SlotPlace(body, jointName)
            ?? throw new InvalidOperationException($"joint {jointName} unreadable");
        var joint = frame.Position.ToVector3() + Vector3.Transform(slot.Position, frame.Rotation);
        var yGround = GroundAt(joint.X + dir.X * wantDist, frame.Position.Y, joint.Z + dir.Z * wantDist);
        var dy = Math.Abs(yGround - joint.Y);
        var horiz = dy < wantDist - 0.1 ? Math.Sqrt(wantDist * wantDist - dy * dy) : 0.2;
        var place = new WorldPosition(joint.X + dir.X * horiz, GroundAt(joint.X + dir.X * horiz, frame.Position.Y, joint.Z + dir.Z * horiz), joint.Z + dir.Z * horiz);
        await Teleport.To(bot, place, new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(bot) ?? place;
        AimAt(botId, feet, joint);
        await Steps(15);

        frame = World.Transform(creature) ?? frame;
        if (Attachments.Capture(EntityRef.Of(creature)) is { } bodyNow && RideSeats.SlotPlace(bodyNow, jointName) is { } sNow) slot = sNow;
        joint = frame.Position.ToVector3() + Vector3.Transform(slot.Position, frame.Rotation);
        feet = World.Position(bot) ?? feet;
        var actual = Vector3.Distance(feet.ToVector3(), joint);
        var picked = Offers.PickOf(bot) == creature;

        var before = readAccepts();
        var offerId = CurrentOfferId(creature);
        if (offerId != 0) Gameplay.Inject.Interact(bot, creature, offerId);
        await Steps(15);
        var accepted = readAccepts() > before;

        Say("PROBE", new JsonObject
        {
            ["mode"] = "joint",
            ["case"] = label,
            ["actual_dist"] = Math.Round(actual, 3),
            ["picked"] = picked,
            ["accepted"] = accepted,
            ["offer_id"] = offerId,
        });
    }

    private async Task ProbeOrdinary(int botId, EntityId bot, EntityId prop, Vector3 dir,
        string label, double wantDist, Func<int> readAccepts)
    {
        var pPos = World.Position(prop) ?? throw new InvalidOperationException("prop vanished");
        var place = new WorldPosition(pPos.X + dir.X * wantDist, GroundAt(pPos.X + dir.X * wantDist, pPos.Y, pPos.Z + dir.Z * wantDist), pPos.Z + dir.Z * wantDist);
        await Teleport.To(bot, place, new TeleportOptions { FindGround = false });
        await Steps(10);
        var feet = World.Position(bot) ?? place;
        AimAt(botId, feet, new Vector3((float)pPos.X, (float)(pPos.Y + 1.0), (float)pPos.Z));
        await Steps(15);

        feet = World.Position(bot) ?? feet;
        var actual = feet.DistanceTo(pPos);
        var pickEnt = Offers.PickOf(bot);
        var picked = pickEnt == prop;
        var before = readAccepts();
        var offerId = CurrentOfferId(prop);
        if (offerId != 0 && label == "near") Gameplay.Inject.Interact(bot, prop, offerId);
        await Steps(15);
        var accepted = readAccepts() > before;

        Say("PROBE", new JsonObject
        {
            ["mode"] = "ordinary",
            ["case"] = label,
            ["actual_dist"] = Math.Round(actual, 3),
            ["picked"] = picked,
            ["pick_entity"] = pickEnt.Value,
            ["prop_entity"] = prop.Value,
            ["accepted"] = accepted,
            ["offer_id"] = offerId,
        });
    }
}
