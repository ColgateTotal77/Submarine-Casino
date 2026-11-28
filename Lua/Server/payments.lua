return function(Casino)
    function Casino.say(text)
        local ok, reason = pcall(function() Game.SendMessage("[Casino] " .. text, ChatMessageType.Server) end)
        if not ok then print("[Casino] Chat delivery failed: " .. tostring(reason)) end
    end

    function Casino.pay(spin)
        local bank = Casino.bank()
        if not bank or bank ~= spin.bank then return end
        local paid = Casino.settle(spin.winnings, bank, spin.wallet)
        local warning = Casino.message(spin.name, spin.winnings, paid)
        if warning then
            Casino.say(warning)
        elseif paid > 0 then
            Casino.say(string.format('Player "%s" won %d marks.', spin.name, paid))
        end
    end

    function Casino.sync(item, entity, property)
        local descriptor = entity.SerializableProperties[Identifier(property)]
        assert(descriptor, "Missing synchronized property: " .. property)
        Networking.CreateEntityEvent(item, Item.ChangePropertyEventData(descriptor, entity))
    end

    function Casino.tags(item, state, clearReels)
        local tags = {}
        for rawTag in item.Tags:gmatch("[^,]+") do
            local tag = rawTag:match("^%s*(.-)%s*$")
            local normalized = tag:lower()
            if normalized ~= "rolling" and normalized ~= "casinobusy" and normalized ~= "casinowin"
                and normalized ~= "casinojackpot" and normalized ~= "casinoloss"
                and not (clearReels and normalized:match("^casinoreel%d_")) then
                tags[#tags + 1] = tag
            end
        end
        if state then tags[#tags + 1] = state end
        item.Tags = table.concat(tags, ",")
        Casino.sync(item, item, "Tags")
    end

    function Casino.reel(item, index, symbol)
        local tags, prefix = {}, "casinoreel" .. index .. "_"
        for raw in item.Tags:gmatch("[^,]+") do
            local tag = raw:match("^%s*(.-)%s*$")
            if tag:lower():sub(1, #prefix) ~= prefix then tags[#tags + 1] = tag end
        end
        tags[#tags + 1] = prefix .. symbol
        item.Tags = table.concat(tags, ",")
        Casino.sync(item, item, "Tags")
    end

    function Casino.access(item, container, allowed)
        container.AllowAccess = allowed
        container.AllowDragAndDrop = allowed
        Casino.sync(item, container, "AllowAccess")
        Casino.sync(item, container, "AllowDragAndDrop")
    end
end
