return function(Casino)
    local pending, sequence = {}, 0
    local function request(entry, client)
        local msg = Networking.Start("casino.removeSpent")
        msg.WriteString(entry.key)
        msg.WriteInt32(entry.token.ID)
        msg.WriteInt32(entry.machine.ID)
        Networking.Send(msg, client.Connection)
        entry.clients[client] = false
        print(string.format("[Casino sync] Request token=%d client=%s", entry.token.ID, client.Name))
    end

    function Casino.retire(token, machine)
        if not Casino.config.deleteSpentTokens then return end
        sequence = sequence + 1
        local key = tostring(Timer.GetTime()) .. ":" .. sequence
        pending[key] = { key = key, id = token.ID, token = token, machine = machine, clients = {},
            deadline = Timer.GetTime() + 30 }
        print(string.format("[Casino sync] Retained token=%d until client deletion acknowledgements", token.ID))
    end

    Networking.Receive("casino.spentRemoved", function(msg, client)
        local key, id, ok, reason = msg.ReadString(), msg.ReadInt32(), msg.ReadBoolean(), msg.ReadString()
        local entry = pending[key]
        if not entry or entry.token.ID ~= id or entry.clients[client] == nil or entry.queued then return end
        if ok then
            entry.clients[client] = true
            print(string.format("[Casino sync] Client confirmed token=%d absent: %s", id, client.Name))
        else
            entry.failed = true
            print(string.format("[Casino sync] Keeping token=%d: %s reported %s", id, client.Name, reason))
        end
    end)

    Hook.Add("think", "casino.deletion", function()
        for key, entry in pairs(pending) do
            if entry.token.Removed then
                print(string.format("[Casino sync] Server deletion complete token=%d", entry.id))
                pending[key] = nil
            elseif Timer.GetTime() >= entry.deadline then
                print(string.format("[Casino sync] token=%d %s", entry.token.ID,
                    entry.queued and "server deletion stalled" or "confirmation timed out; retained in tray"))
                pending[key] = nil
            elseif not entry.queued and not entry.failed then
                local ready = true
                for _, client in ipairs(Client.ClientList) do
                    if entry.clients[client] == nil then request(entry, client) end
                    if not entry.clients[client] then ready = false end
                end
                if ready then
                    entry.queued = true
                    print(string.format("[Casino sync] All connected clients confirmed; queue server removal token=%d", entry.token.ID))
                    Entity.Spawner.AddItemToRemoveQueue(entry.token)
                end
            end
        end
    end)
    Hook.Add("roundEnd", "casino.deletion.reset", function() pending = {} end)
    Hook.Add("roundStart", "casino.deletion.recover", function()
        for machine in Item.ItemList do
            if Casino.onSubmarine(machine, "slotmachine") then
                local containers = Casino.containers(machine)
                if #containers == 3 then
                    for token in containers[3].Inventory.AllItems do
                        if token.Prefab.Identifier.Value == "gamblingchip" then Casino.retire(token, machine) end
                    end
                end
            end
        end
    end)
end
