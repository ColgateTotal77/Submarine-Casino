return function(Casino)
    local pending, nextCheck = {}, 0
    local function reply(key, entry, ok, reason)
        local msg = Networking.Start("casino.spentRemoved")
        msg.WriteString(key)
        msg.WriteInt32(entry.id)
        msg.WriteBoolean(ok)
        msg.WriteString(reason or "")
        Networking.Send(msg)
        print(string.format("[Casino sync] CLIENT token=%d %s", entry.id, ok and "absent; acknowledged" or reason))
        pending[key] = nil
    end

    Networking.Receive("casino.removeSpent", function(msg)
        local key, id, machine = msg.ReadString(), msg.ReadInt32(), msg.ReadInt32()
        pending[key] = { id = id, machine = machine, deadline = Timer.GetTime() + 20 }
        print(string.format("[Casino sync] CLIENT waiting for token=%d in machine=%d tray", id, machine))
    end)
    Hook.Add("think", "casino.client.deletion", function()
        local now = Timer.GetTime()
        if now < nextCheck then return end
        nextCheck = now + 0.1
        for key, entry in pairs(pending) do
            local token = Entity.FindEntityByID(entry.id)
            if not token then
                reply(key, entry, true)
            elseif now >= entry.deadline then
                reply(key, entry, false, "tray synchronization timed out")
            elseif LuaUserData.IsTargetType(token, "Barotrauma.Item")
                and token.Prefab.Identifier.Value == "gamblingchip" then
                local machine = Entity.FindEntityByID(entry.machine)
                if machine and LuaUserData.IsTargetType(machine, "Barotrauma.Item") then
                    local containers = Casino.containers(machine)
                    if #containers == 3 and token.ParentInventory == containers[3].Inventory then
                        print(string.format("[Casino sync] CLIENT tray seen token=%d; removing local copy", entry.id))
                        local ok, reason = pcall(function() token.Remove() end)
                        if ok and Entity.FindEntityByID(entry.id) == nil then
                            reply(key, entry, true)
                        else
                            reply(key, entry, false, "local removal failed: " .. tostring(reason))
                        end
                    end
                end
            end
        end
    end)
    Hook.Add("roundEnd", "casino.client.deletion.reset", function() pending = {} end)
end
