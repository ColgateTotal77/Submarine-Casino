local Casino = dofile("Lua/Shared/casino.lua")
local config = dofile("Lua/config.lua")
local function result(a, b, c, expected)
    assert(Casino.result({ a, b, c }, config) == expected)
end
result("seven", "seven", "seven", 2500)
result("king", "king", "king", 1000)
result("queen", "queen", "queen", 800)
result("club", "club", "club", 300)
result("club", "spade", "club", 150)
result("king", "queen", "king", 150)
result("heart", "diamond", "heart", 150)
result("seven", "king", "queen", 0)

for _, balance in ipairs({ 0, 100, 600, 1000 }) do
    local bank, wallet = { Balance = balance }, { Balance = 0 }
    bank.TryDeduct = function(amount)
        if amount > bank.Balance then return false end
        bank.Balance = bank.Balance - amount
        return true
    end
    wallet.Give = function(amount) wallet.Balance = wallet.Balance + amount end
    local paid = Casino.settle(600, bank, wallet)
    assert(paid == math.min(600, balance))
    assert(bank.Balance + wallet.Balance == balance)
    local second = Casino.settle(600, bank, wallet)
    assert(second == math.min(600, balance - paid))
    assert(bank.Balance + wallet.Balance == balance)
end
assert(Casino.settle(600, { Balance = 100, TryDeduct = function() return false end }, {}) == 0)
assert(Casino.message("Alice", 600, 600) == nil)
assert(Casino.message("Alice", 600, 0):find("only 0 marks", 1, true))
assert(Casino.roll(config, function() return 0 end)[1] == "seven")
assert(Casino.rollRaw(config, function() return 0.999 end)[1] == "club")
local odds = Casino.odds(config)
assert(math.abs(odds.jackpot - (1 - config.bigWinDowngrade) / 2197) < 1e-12)
assert(math.abs(odds.win - 193 / 2197) < 1e-12)
assert(math.abs(odds.expected - 19.4) < 1e-10)
local function roll(draws)
    local index = 0
    return Casino.roll(config, function()
        index = index + 1
        return assert(draws[index])
    end)
end
for _, symbolDraw in ipairs({ 0, 0.1, 0.25 }) do
    local converted = roll({ symbolDraw, symbolDraw, symbolDraw, 0.99, 0.1, 0.25, 0.1 })
    local amount, category = Casino.result(converted, config)
    assert(amount == 150 and category == "color")
    assert(Casino.result(roll({ symbolDraw, symbolDraw, symbolDraw, 0 }), config) > 150)
end
assert(Casino.result(roll({ 0, 0.1, 0.25 }), config) == 0)
assert(Casino.result(roll({ 0.999, 0.999, 0.999 }), config) == 300)
assert(Casino.result(roll({ 0.1, 0.25, 0.1 }), config) == 150)
print(string.format("Tests passed. Jackpot: %.4f%%; any win: %.2f%%; expected payout: %.2f marks/spin",
    odds.jackpot * 100, odds.win * 100, odds.expected))
