-- SPDX-License-Identifier: MIT
-- lab-orders.go <enemy> <target> <seconds>: the enemy goes for the target; lab-orders.cancel ends that order.
-- Every order's answer is also one line in the log, for the lab.
local last

emf.command("go", ": an enemy goes for a target", function(world, args)
  local id, why = emf.enemy_order(world, tonumber(args[1]), tonumber(args[2]), {seconds = tonumber(args[3])})
  last = id
  local text = id and ("lab-orders: order " .. tostring(id) .. " taken") or ("lab-orders: no order: " .. tostring(why))
  emf.log(text)
  emf.reply(text)
end, {players = true})

emf.command("cancel", ": ends the last order", function(world, args)
  local text = "lab-orders: cancelled " .. tostring(last and emf.enemy_order_cancel(last))
  emf.log(text)
  emf.reply(text)
end, {players = true})
