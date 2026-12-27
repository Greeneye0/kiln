-- SPDX-License-Identifier: GPL-3.0-or-later
-- Let Lua itself handle yields, multireturns and arbitrary error objects.
-- Only a userdata error can carry an mlua panic. Pass a thunk so Rust can
-- catch the panic when reading it, before a script can swallow the failure.
local observe, trace = ...
local protect, resume, wrap = xpcall, coroutine.resume, coroutine.wrap
local function inspect(err, thread)
    if type(err) == "userdata" then observe(function() return err end, false, thread) end
    return err
end
local function caught(err) return inspect(err) end
local bare = pcall
local function call(f, ...) return protect(f, caught, ...) end
function pcall(...)
    if select("#", ...) == 0 then return bare() end
    return call(...)
end
function xpcall(f, handler, ...)
    if type(handler) ~= "function" then return protect(f, handler, ...) end
    return protect(f, function(err) return handler(inspect(err)) end, ...)
end
local function resumed(thread, ok, ...)
    if not ok then inspect((...), thread) end
    return ok, ...
end
function coroutine.resume(thread, ...) return resumed(thread, resume(thread, ...)) end
-- wrap closes the thread before propagating its error, so look inside first.
local function unwrap(ok, ...)
    if not ok then error((...), 0) end
    return ...
end
function coroutine.wrap(f)
    if type(f) ~= "function" then return wrap(f) end
    return wrap(function(...) return unwrap(protect(f, caught, ...)) end)
end
return function(err)
    if type(err) == "userdata" then
        observe(function() return err end, true)
        return err
    end
    observe(nil, true)
    return trace(tostring(err))
end
