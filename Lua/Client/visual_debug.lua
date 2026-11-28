return function(Casino)
    if not Casino.config.debugVisuals then return end
    local watched, nextScan, nextCheck = {}, 0, 0
    local function state(item)
        local tags, flags = {}, {}
        for raw in item.Tags:gmatch("[^,]+") do
            local tag = raw:match("^%s*(.-)%s*$"):lower()
            if tag == "rolling" or tag:match("^casino") then
                tags[#tags + 1], flags[tag] = tag, true
            end
        end
        table.sort(tags)
        return table.concat(tags, ","), flags.rolling == true
    end

    Hook.Add("think", "casino.visual.debug", function()
        local now = Timer.GetTime()
        if now < nextCheck then return end
        nextCheck = now + 0.1
        if now >= nextScan then
            nextScan = now + 1
            for item in Item.ItemList do
                if item.Prefab.Identifier.Value == "slotmachine" and item.Submarine == Submarine.MainSub
                    and not item.Removed and not watched[item] then
                    watched[item] = {}
                    print(string.format("[Casino visual] CLIENT watch machine=%d t=%.3f prefab=%s",
                        item.ID, now, tostring(item.Prefab.ContentPackage.Name)))
                end
            end
        end
        for item, observed in pairs(watched) do
            if item.Removed or item.Submarine ~= Submarine.MainSub then
                watched[item] = nil
            else
                local signature, rolling = state(item)
                if rolling and not observed.rollingAt then observed.rollingAt = now end
                local elapsed = observed.rollingAt and now - observed.rollingAt or 0
                if signature ~= observed.signature then
                    print(string.format("[Casino visual] CLIENT machine=%d t=%.3f rolling=%s rollingFor=%.3f tags=%s",
                        item.ID, now, tostring(rolling), elapsed, signature))
                    observed.signature = signature
                end
                if not rolling then
                    observed.rollingAt, observed.warned = nil, nil
                elseif elapsed > Casino.config.spinSeconds + 1 and not observed.warned then
                    observed.warned = true
                    print(string.format("[Casino visual] CLIENT prolonged animation machine=%d t=%.3f rollingFor=%.3f tags=%s",
                        item.ID, now, elapsed, signature))
                end
            end
        end
    end)
    Hook.Add("roundEnd", "casino.visual.debug.reset", function() watched = {} end)
    print("[Casino visual] CLIENT observer enabled; polling tags every 0.1s (not modifying visuals).")
end
