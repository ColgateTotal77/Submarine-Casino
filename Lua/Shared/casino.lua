local Casino = {}
local symbols = { "seven", "king", "queen", "spade", "heart", "diamond", "club" }
local colors = { king = "yellow", queen = "yellow", spade = "black", club = "black", heart = "red", diamond = "red" }

function Casino.validate(config)
    local total = 0
    for _, symbol in ipairs(symbols) do
        local weight = config.weights[symbol]
        assert(type(weight) == "number" and weight >= 0 and weight < math.huge, "Invalid weight: " .. symbol)
        total = total + weight
    end
    assert(total > 0 and total < math.huge, "Weights must have a positive finite sum")
    for _, key in ipairs({ "seven", "king", "queen", "suit", "color" }) do
        local amount = config.payouts[key]
        assert(type(amount) == "number" and amount >= 0 and amount < math.huge and amount % 1 == 0,
            "Invalid payout: " .. key)
    end
    local downgrade = config.bigWinDowngrade
    assert(type(downgrade) == "number" and downgrade >= 0 and downgrade <= 1,
        "Big-win downgrade must be in [0, 1]")
    if downgrade > 0 then
        local counts, hasColorWin = {}, false
        for _, symbol in ipairs(symbols) do
            local color = colors[symbol]
            if color and config.weights[symbol] > 0 then
                counts[color] = (counts[color] or 0) + 1
                if counts[color] > 1 then hasColorWin = true end
            end
        end
        assert(hasColorWin and config.payouts.color > 0, "Configuration must allow small color wins")
        for _, category in ipairs({ "seven", "king", "queen" }) do
            assert(config.payouts[category] >= config.payouts.color, "Big prizes must cover the color prize")
        end
    end
    return total
end

function Casino.rollRaw(config, random)
    local total = Casino.validate(config)
    local reels = {}
    for i = 1, 3 do
        local value = random() * total
        assert(value >= 0 and value < total, "Random source must return a value in [0, 1)")
        for _, symbol in ipairs(symbols) do
            value = value - config.weights[symbol]
            if value < 0 then
                reels[i] = symbol
                break
            end
        end
    end
    return reels
end

function Casino.roll(config, random)
    local reels = Casino.rollRaw(config, random)
    local _, category = Casino.result(reels, config)
    if (category == "seven" or category == "king" or category == "queen")
        and random() >= 1 - config.bigWinDowngrade then
        -- Generate a genuine small win before displaying any reels; never turn wins into losses.
        repeat
            reels = Casino.rollRaw(config, random)
            _, category = Casino.result(reels, config)
        until category == "color"
    end
    return reels
end

function Casino.result(reels, config)
    local a, b, c = table.unpack(reels)
    if a == b and b == c then
        local category = config.payouts[a] and a or "suit"
        return config.payouts[category], category
    end
    if colors[a] and colors[a] == colors[b] and colors[b] == colors[c] then
        return config.payouts.color, "color"
    end
    return 0, "loss"
end

-- Called once by the server at settlement; never reserves funds or creates debt.
function Casino.settle(winnings, bank, wallet)
    local paid = math.min(winnings, math.max(0, bank.Balance))
    if paid == 0 then return 0 end
    if not bank.TryDeduct(paid) then return 0 end
    wallet.Give(paid)
    return paid
end

function Casino.message(name, winnings, paid)
    if winnings == 0 or paid == winnings then return nil end
    return string.format('Player "%s" won %d marks, but received only %d marks because the submarine bank had insufficient funds.',
        name, winnings, paid)
end

function Casino.odds(config)
    local total = Casino.validate(config)
    local winChance, expected = 0, 0
    for _, a in ipairs(symbols) do
        for _, b in ipairs(symbols) do
            for _, c in ipairs(symbols) do
                local probability = config.weights[a] * config.weights[b] * config.weights[c] / total ^ 3
                local payout, category = Casino.result({ a, b, c }, config)
                if payout > 0 then winChance = winChance + probability end
                if category == "seven" or category == "king" or category == "queen" then
                    payout = payout * (1 - config.bigWinDowngrade) + config.payouts.color * config.bigWinDowngrade
                end
                expected = expected + probability * payout
            end
        end
    end
    return { jackpot = (config.weights.seven / total) ^ 3 * (1 - config.bigWinDowngrade),
        win = winChance, expected = expected }
end

return Casino
