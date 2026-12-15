-- SPDX-License-Identifier: MIT
local api = emf.libraries
if not api then
    emf.log("Lua quotes needs Kiln's bundled Lua host with library support.")
    return
end

local token, problem = api.subscribe("priceboard:events.quoted", 1, function(world, event, err)
    if not err then emf.log("Quote requested by " .. event.shop) end
end)
if not token then emf.log(problem) end

local sent = false
emf.on_tick(function(world)
    if sent or not world:is_server() then return end
    local queued, why = api.call(world, "priceboard:api.quote", 1, {quantity = 3},
        function(w, quote, err)
            if err then emf.log(err)
            elseif quote.error then emf.log(quote.error)
            else emf.log("Total = " .. quote.total) end
        end)
    -- Allow the provider time to register on its first server tick.
    if not queued and why == "unavailable" then return end
    sent = true
    if not queued then emf.log(why) end
end)
