local hooks, receivers, sent, removed = {}, {}, {}, {}
local Timing = { TotalTime = 0 }
Timer = { GetTime = function() return Timing.TotalTime end }
Hook = { Add = function(_, name, callback) hooks[name] = callback end }
local function message(values)
    local index, msg = 0, { values = values or {} }
    local function read() index = index + 1 return msg.values[index] end
    msg.ReadString, msg.ReadInt32, msg.ReadBoolean = read, read, read
    local function write(value) msg.values[#msg.values + 1] = value end
    msg.WriteString, msg.WriteInt32, msg.WriteBoolean = write, write, write
    return msg
end
Networking = {
    Start = function(name) local msg = message() msg.name = name return msg end,
    Send = function(msg, connection) sent[#sent + 1] = { msg = msg, connection = connection } end,
    Receive = function(name, callback) receivers[name] = callback end,
}
local alice, bob, newcomer = { Name = 'Alice', Connection = {} }, { Name = 'Bob', Connection = {} },
    { Name = 'New', Connection = {} }
Client = { ClientList = { alice, bob } }
local registry = {}
Entity = { FindEntityByID = function(id) return registry[id] end,
    Spawner = { AddItemToRemoveQueue = function(token) removed[#removed + 1] = token end } }
LuaUserData = { IsTargetType = function(entity) return entity.item end }
local tray = {}
local machine = { ID = 459, item = true }
local Casino = { config = { deleteSpentTokens = true },
    containers = function() return { {}, {}, { Inventory = tray } } end }
dofile('Lua/Server/deletion.lua')(Casino)
dofile('Lua/Client/deletion.lua')(Casino)
local function serverTick() hooks['casino.deletion']() end
local function clientTick() Timing.TotalTime = Timing.TotalTime + 0.2 hooks['casino.client.deletion']() end
local function acknowledge(key, id, client, ok)
    receivers['casino.spentRemoved'](message({ key, id, ok ~= false, '' }), client)
end

local serverToken = { ID = 5645 }
Casino.retire(serverToken, machine)
serverTick()
assert(#sent == 2 and #removed == 0)
local request = sent[1].msg.values
local key = request[1]
-- A fabricated acknowledgement from a client never requested cannot free an ID.
acknowledge(key, 5645, newcomer)
serverTick()
assert(#removed == 0)

-- Client waits until the synchronized tray move, not just a removal instruction.
local clientToken = { ID = 5645, item = true, Prefab = { Identifier = { Value = 'gamblingchip' } },
    ParentInventory = {} }
registry[459], registry[5645] = machine, clientToken
clientToken.Remove = function() registry[5645] = nil end
receivers['casino.removeSpent'](message(request))
clientTick()
assert(registry[5645] == clientToken and #sent == 2)
clientToken.ParentInventory = tray
clientTick()
assert(registry[5645] == nil)
local reply = sent[#sent].msg
assert(reply.name == 'casino.spentRemoved' and reply.values[3] == true)
receivers['casino.spentRemoved'](message(reply.values), alice)
serverTick()
assert(#removed == 0) -- Bob still has not confirmed.

-- Already-absent tokens are safe to acknowledge; server waits for all clients.
receivers['casino.removeSpent'](message(request))
clientTick()
receivers['casino.spentRemoved'](message(sent[#sent].msg.values), bob)
serverTick()
assert(#removed == 1 and removed[1] == serverToken)
serverTick()
assert(#removed == 1)
serverToken.Removed = true
serverTick()

-- Missing acknowledgements retain the entity, including late acknowledgements.
Casino.retire({ ID = 5646 }, machine)
serverTick()
local timedOutKey = sent[#sent].msg.values[1]
Timing.TotalTime = Timing.TotalTime + 31
serverTick()
acknowledge(timedOutKey, 5646, alice)
acknowledge(timedOutKey, 5646, bob)
serverTick()
assert(#removed == 1)

-- A newly connected client must confirm before deletion is queued.
Casino.retire({ ID = 5647 }, machine)
serverTick()
local joinedKey = sent[#sent].msg.values[1]
acknowledge(joinedKey, 5647, alice)
acknowledge(joinedKey, 5647, bob)
Client.ClientList = { alice, bob, newcomer }
serverTick()
assert(#removed == 1 and sent[#sent].connection == newcomer.Connection)
acknowledge(joinedKey, 5647, newcomer)
serverTick()
assert(#removed == 2)

-- Explicit client failure retains the token even if other peers acknowledge.
Casino.retire({ ID = 5648 }, machine)
serverTick()
local failedKey = sent[#sent].msg.values[1]
acknowledge(failedKey, 5648, alice, false)
acknowledge(failedKey, 5648, bob)
acknowledge(failedKey, 5648, newcomer)
serverTick()
assert(#removed == 2)
hooks['casino.deletion.reset']()
Timing.TotalTime = Timing.TotalTime + 31
serverTick()
assert(#removed == 2)
Casino.config.deleteSpentTokens = false
Casino.retire({ ID = 5649 }, machine)
serverTick()
assert(#removed == 2)
-- Retry a retained token at the start of a new round.
Casino.config.deleteSpentTokens = true
local recovered = { ID = 5671, Prefab = { Identifier = { Value = 'gamblingchip' } } }
Item = { ItemList = function(_, previous) if not previous then return machine end end }
tray.AllItems = function(_, previous) if not previous then return recovered end end
Casino.onSubmarine = function(candidate) return candidate == machine end
hooks['casino.deletion.recover']()
serverTick()
local recoveredKey = sent[#sent].msg.values[1]
for _, client in ipairs(Client.ClientList) do acknowledge(recoveredKey, 5671, client) end
serverTick()
assert(#removed == 3 and removed[3] == recovered)
print('Deletion tests passed: synchronization barrier, ACKs, joiners, timeout fallback, round recovery.')
