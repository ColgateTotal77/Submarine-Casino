return function(Casino)
    local spins, displays = {}, {}
    local interfaceType = "Barotrauma.Items.Components.CustomInterface"
    local sequence = 0
    local function trace(item, spin, event)
        if not Casino.config.debugVisuals then return end
        local now = Timer.GetTime()
        print(string.format("[Casino visual] SERVER machine=%d spin=%d t=%.3f elapsed=%.3f event=%s tags=%s",
            item.ID, spin.sequence, now, now - spin.startedAt, event, item.Tags))
    end

    local function finish(item, spin)
        if spins[item] ~= spin then return end
        trace(item, spin, "finish.begin")
        spins[item] = nil -- Clear before payment: timers and round-end cannot pay twice.
        local paid, reason = pcall(Casino.pay, spin)
        if not paid then print("[Casino] Payout failed: " .. tostring(reason)) end
        if item.Removed then return end
        Casino.access(item, spin.container, true)
        local state = spin.winnings == 0 and "casinoloss"
            or spin.category == "seven" and "casinojackpot" or "casinowin"
        Casino.tags(item, state)
        trace(item, spin, "finish." .. state)
        displays[item] = spin
        Timer.Wait(function()
            if displays[item] ~= spin or spins[item] then return end
            displays[item] = nil
            if not item.Removed then
                Casino.tags(item)
                trace(item, spin, "result.cleared")
            end
        end, 5000)
    end

    function Casino.start(item, client)
        if spins[item] or not client or not client.Character or client.Character.IsDead then return end
        local character = client.Character
        if not item.CanClientAccess(client) then return end
        local containers = Casino.containers(item)
        if #containers ~= 3 then
            Casino.say("Slot machine has an outdated layout. Restart client and server to load v0.1.7.")
            return
        end
        local reelsContainer, tokenContainer, spentContainer = containers[1], containers[2], containers[3]
        for _ in spentContainer.Inventory.AllItems do
            Casino.say("Previous token is still synchronizing. No new token consumed.")
            return
        end
        for _ in reelsContainer.Inventory.AllItems do
            Casino.say("Legacy reel items detected. Replace this old machine before playing.")
            return
        end
        local token
        for contained in tokenContainer.Inventory.AllItems do
            if contained.Prefab.Identifier.Value == "gamblingchip" then token = contained break end
        end
        if not token then return end
        local reels = Casino.roll(Casino.config, math.random)
        local winnings, category = Casino.result(reels, Casino.config)
        sequence = sequence + 1
        local spin = { wallet = character.Wallet, name = client.Name, container = tokenContainer,
            winnings = winnings, category = category, bank = Casino.bank(),
            sequence = sequence, startedAt = Timer.GetTime() }
        spins[item], displays[item] = spin, nil
        Casino.tags(item, "casinomanaged,Rolling,casinobusy", true)
        Casino.access(item, tokenContainer, false)
        if not spentContainer.Inventory.TryPutItem(token, nil, nil, true, false, false) then
            spins[item] = nil
            Casino.tags(item)
            Casino.access(item, tokenContainer, true)
            Casino.say("Token synchronization buffer unavailable; token not consumed.")
            return
        end
        tokenContainer.Inventory.CreateNetworkEvent()
        spentContainer.Inventory.CreateNetworkEvent()
        if Casino.retire then Casino.retire(token, item) end
        trace(item, spin, "start")
        print(string.format("[Casino] Spin: player=%s machine=%d token=%d reels=%s payout=%d",
            client.Name, item.ID, token.ID, table.concat(reels, ","), winnings))
        for index, symbol in ipairs(reels) do
            Timer.Wait(function()
                if spins[item] ~= spin or item.Removed then return end
                Casino.reel(item, index, symbol)
                trace(item, spin, "reel." .. index .. "." .. symbol)
            end, Casino.config.spinSeconds * index / 3 * 1000)
        end
        Timer.Wait(function() finish(item, spin) end, Casino.config.spinSeconds * 1000 + 100)
    end

    -- This prefab has exactly one button. Consume its request without echoing vanilla OnUse effects.
    Hook.Patch("casino.request", interfaceType, "ServerEventRead", function(instance, parameters)
        if not Casino.onSubmarine(instance.Item, "slotmachine") then return end
        parameters.PreventExecution = true
        local pressed = parameters["msg"].ReadBoolean()
        if pressed then Casino.start(instance.Item, parameters["c"]) end
    end, Hook.HookMethodType.Before)

    Hook.Add("roundEnd", "casino.finish", function()
        local pending = {}
        for item, spin in pairs(spins) do pending[#pending + 1] = { item, spin } end
        for _, entry in ipairs(pending) do finish(entry[1], entry[2]) end
    end)
    Hook.Add("roundStart", "casino.reset", function()
        spins, displays = {}, {}
    end)
end
