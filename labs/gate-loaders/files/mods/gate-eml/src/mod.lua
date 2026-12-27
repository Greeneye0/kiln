-- SPDX-License-Identifier: MIT
-- 777 metal scraps go on one stack: a number that neither the game nor another mod of this lab has
for _, item in ipairs(game.assets.get_resources_by_type("keen::ItemInfo")) do
    if item.data.debugName == "Material_T1_Metal_Scraps" then
        item.data.maxStackSize = 777
    end
end
