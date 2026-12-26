-- SPDX-License-Identifier: MIT
-- A mod with a mistake: from its second look at the world on it fails, each time that it is called
local looks = 0

return {
    update_interval_ms = 500,
    on_update = function()
        if runtime.world.session_id() == 0 then return end
        looks = looks + 1
        if looks < 2 then return end
        shroudforge.log.info("gate-shroudforge-fault: fails now")
        error("this mod's mistake")
    end,
}
