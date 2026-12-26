-- SPDX-License-Identifier: MIT
-- What mods/tests/sf-probe does, once: ShroudForge writes a field of the running game and reads it back. Five seconds after the world runs it says
-- that it is still called. By then the mod beside it, gate-shroudforge-fault, has failed
local overrides, told, calls = runtime.overrides.new(), nil, 0

local function say(what)
    if what ~= told then
        told = what
        shroudforge.log.info("gate-shroudforge: " .. what)
    end
end

return {
    update_interval_ms = 50,  -- the game lets ShroudForge in between two steps only, so it has to ask often
    on_update = function()
        if runtime.world.session_id() == 0 then return say("waits for a world") end
        calls = calls + 1
        if calls == 100 then shroudforge.log.info("gate-shroudforge: called a hundred times in the world") end
        overrides:begin_update()
        overrides:restore_disabled(function(key) return shroudforge.settings.get(key, false) == true end)
        local service, why = runtime.services.get("ecs::GameSettings")
        if not service then return say("waits: " .. tostring(why)) end
        local target, missing = runtime.overrides.service(service, "enableDurability")
        if not target then return say("waits: " .. tostring(missing)) end
        overrides:apply(target.key, "noWear", target, function() return false end)
        if overrides.fault then return say("the write failed: " .. tostring(overrides.fault)) end
        if overrides.writes > 0 and overrides.waiting_count == 0 then say("written and read back") end
    end,
}
