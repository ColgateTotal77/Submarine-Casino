local path = (...):gsub("\\", "/")
local Casino = dofile(path .. "/Lua/Shared/casino.lua")
Casino.config = dofile(path .. "/Lua/config.lua")
Casino.validate(Casino.config)
assert(type(Casino.config.spinSeconds) == "number" and Casino.config.spinSeconds > 0
    and Casino.config.spinSeconds < math.huge, "Invalid spin duration")
dofile(path .. "/Lua/Shared/machines.lua")(Casino)

if SERVER then
    dofile(path .. "/Lua/Server/payments.lua")(Casino)
    dofile(path .. "/Lua/Server/deletion.lua")(Casino)
    dofile(path .. "/Lua/Server/spins.lua")(Casino)
    dofile(path .. "/Lua/Server/purchases.lua")(Casino)
elseif CLIENT then
    dofile(path .. "/Lua/Client/machines.lua")(Casino)
    dofile(path .. "/Lua/Client/deletion.lua")(Casino)
    dofile(path .. "/Lua/Client/visual_debug.lua")(Casino)
end
local odds = Casino.odds(Casino.config)
print(string.format("[Submarine Casino] v0.1.7 %s loaded; tag-only reels, one-token sync buffer; return: %.2f%% (before bank caps).",
    SERVER and "SERVER" or "CLIENT", odds.expected / Casino.config.tokenPrice * 100))
