-- Minimal game doubles: validates server control flow, not real engine synchronization.
local patches, hooks, timers, messages = {}, {}, {}, {}
Hook = { HookMethodType = { Before = 1, After = 2 } }
Hook.Patch = function(name, _, _, callback) patches[name] = callback end
Hook.Add = function(_, name, callback) hooks[name] = callback end
local clock = 0
Timer = {
    GetTime = function() return clock end,
    Wait = function(callback, delay) timers[#timers + 1] = { callback, clock + delay / 1000 } end,
}
Identifier = function(value) return value end
LuaUserData = { MakeFieldAccessible = function() end, MakeMethodAccessible = function() end,
    IsTargetType = function(object) return object.isContainer end }
Descriptors = { ['Barotrauma.Items.Components.Fabricator'] = {} }
Networking = { CreateEntityEvent = function() end }
Item = { ChangePropertyEventData = function() return {} end }
ChatMessageType = { Server = 1 }
Submarine = { MainSub = {} }
local function iterable(values)
    return function(_, previous)
        if previous == nil then return values[1] end
        for index, value in ipairs(values) do
            if value == previous then return values[index + 1] end
        end
    end
end
local function wallet(balance)
    local result = { Balance = balance }
    result.TryDeduct = function(amount)
        if amount > result.Balance then return false end
        result.Balance = result.Balance - amount
        return true
    end
    result.Give = function(amount) result.Balance = result.Balance + amount end
    return result
end
local bank = wallet(100)
Game = { IsMultiplayer = true, GameSession = { Campaign = { Bank = bank } },
    SendMessage = function(text) messages[#messages + 1] = text end }
local function inventory()
    local values, result = {}, {}
    result.AllItems = iterable(values)
    result.RemoveItem = function(item)
        for index, value in ipairs(values) do
            if value == item then table.remove(values, index) break end
        end
        item.ParentInventory = nil
    end
    result.add = function(item)
        values[#values + 1] = item
        item.ParentInventory = result
    end
    result.count = function() return #values end
    result.updates = 0
    result.CreateNetworkEvent = function() result.updates = result.updates + 1 end
    result.TryPutItem = function(item)
        if result.full or (result.limit and #values >= result.limit) then return false end
        if item.ParentInventory then item.ParentInventory.RemoveItem(item) end
        result.add(item)
        return true
    end
    return result
end
local function machine(identifier)
    local reels, tokens, spent = inventory(), inventory(), inventory()
    spent.limit = 1
    local containers = {
        { isContainer = true, Inventory = reels },
        { isContainer = true, Inventory = tokens },
        { isContainer = true, Inventory = spent },
    }
    for _, container in ipairs(containers) do
        container.SerializableProperties = { AllowAccess = true, AllowDragAndDrop = true }
    end
    return { ID = 459, Submarine = Submarine.MainSub, Prefab = { Identifier = { Value = identifier } },
        Components = iterable(containers), Tags = 'slotmachine', SerializableProperties = { Tags = true },
        CanClientAccess = function() return true end }, reels, tokens, containers[2], spent
end
local function token() return { ID = 5528, Prefab = { Identifier = { Value = 'gamblingchip' } } } end
local removals, confirmed = {}, {}
Entity = { Spawner = {
    AddItemToRemoveQueue = function() error('Spent-token IDs must not be freed') end,
    AddItemToSpawnQueue = function() error('Casino must not spawn reel entities') end,
} }
ItemPrefab = { GetItemPrefab = function(value) return { Identifier = { Value = value } } end }
local function runTimers()
    -- Simulate successful cleanup; actual ACK/deletion behavior is covered in deletion.lua.
    for _, token in ipairs(confirmed) do
        if token.ParentInventory then token.ParentInventory.RemoveItem(token) end
    end
    confirmed = {}
    for _, removed in ipairs(removals) do
        if removed.ParentInventory then removed.ParentInventory.RemoveItem(removed) end
        removed.Removed = true
    end
    removals = {}
    local pending = timers
    timers = {}
    table.sort(pending, function(a, b) return a[2] < b[2] end)
    for _, timer in ipairs(pending) do
        clock = math.max(clock, timer[2])
        timer[1]()
    end
end
local Casino = dofile('Lua/Shared/casino.lua')
Casino.config = dofile('Lua/config.lua')
dofile('Lua/Shared/machines.lua')(Casino)
dofile('Lua/Server/payments.lua')(Casino)
dofile('Lua/Server/spins.lua')(Casino)
dofile('Lua/Server/purchases.lua')(Casino)
Casino.retire = function(token) confirmed[#confirmed + 1] = token end
Casino.roll = function() return { 'king', 'king', 'king' } end

local item, reels, tokens, container, spent = machine('slotmachine')
local alice = { Name = 'Alice', Character = { Wallet = wallet(0) } }
local bob = { Name = 'Bob', Character = { Wallet = wallet(0) } }
tokens.add(token())
tokens.add(token())
Casino.start(item, alice)
assert(tokens.count() == 1 and spent.count() == 1 and not container.AllowAccess)
assert(tokens.updates > 0 and spent.updates > 0)
Casino.start(item, bob)
assert(tokens.count() == 1 and spent.count() == 1)
runTimers()
assert(alice.Character.Wallet.Balance == 100 and bob.Character.Wallet.Balance == 0)
assert(bank.Balance == 0 and container.AllowAccess and reels.count() == 0 and tokens.count() == 1)
for index = 1, 3 do assert(item.Tags:find('casinoreel' .. index .. '_king', 1, true)) end
assert(messages[#messages]:find('Alice', 1, true) and messages[#messages]:find('only 100 marks', 1, true))
runTimers()
assert(alice.Character.Wallet.Balance == 100)
Casino.start(item, bob)
runTimers()
assert(bob.Character.Wallet.Balance == 0)
assert(messages[#messages]:find('only 0 marks', 1, true))

-- Successful/failed personal purchases and blocked bank-funded purchases.
local exchange = machine('tokenexchange')
local buyer = { Wallet = wallet(500) }
local fabricator = { Item = exchange, user = buyer,
    fabricatedItem = { RequiredMoney = 100, TargetItem = { Identifier = { Value = 'gamblingchip' } } } }
patches['casino.purchase.before'](fabricator)
buyer.Wallet.TryDeduct(100)
patches['casino.purchase.after'](fabricator)
assert(bank.Balance == 100 and buyer.Wallet.Balance == 400)
patches['casino.purchase.after'](fabricator)
assert(bank.Balance == 100)
patches['casino.purchase.before'](fabricator)
patches['casino.purchase.after'](fabricator)
assert(bank.Balance == 100)
local cancelled = 0
fabricator.CancelFabricating = function() cancelled = cancelled + 1 end
for _, balance in ipairs({ 0, 50, 99 }) do
    buyer.Wallet.Balance = balance
    local parameters = {}
    patches['casino.purchase.before'](fabricator, parameters)
    assert(parameters.PreventExecution and cancelled > 0)
    patches['casino.purchase.after'](fabricator)
    assert(bank.Balance == 100 and buyer.Wallet.Balance == balance)
end
assert(cancelled == 3)
buyer.Wallet.Balance = 100
local parameters = {}
patches['casino.purchase.before'](fabricator, parameters)
assert(not parameters.PreventExecution)
buyer.Wallet.TryDeduct(100)
patches['casino.purchase.after'](fabricator)
assert(buyer.Wallet.Balance == 0 and bank.Balance == 200)
buyer.Wallet.Balance = 100
exchange.Submarine = {}
patches['casino.purchase.before'](fabricator)
buyer.Wallet.TryDeduct(100)
patches['casino.purchase.after'](fabricator)
assert(bank.Balance == 200) -- Outpost purchases stay unchanged.

-- Concurrent machines settle sequentially, and round-end callbacks cannot double-pay.
bank.Balance = 1500
local second, _, secondTokens = machine('slotmachine')
tokens.add(token())
secondTokens.add(token())
Casino.start(item, alice)
Casino.start(second, bob)
hooks['casino.finish']()
assert(bank.Balance == 0)
assert(alice.Character.Wallet.Balance + bob.Character.Wallet.Balance == 1600)
runTimers()
assert(alice.Character.Wallet.Balance + bob.Character.Wallet.Balance == 1600)
-- Tag cleanup must survive the engine's case normalization and comma spacing.
item.Tags = 'slotmachine, rolling, CasinoWin, custom'
Casino.tags(item)
assert(item.Tags == 'slotmachine,custom')

-- Consume the button message without broadcasting the original effects back to clients.
hooks['casino.reset']()
tokens.add(token())
local interface = { Item = item }
local parameters = { c = alice, msg = { ReadBoolean = function() return false end } }
patches['casino.request'](interface, parameters)
assert(parameters.PreventExecution and #removals == 0)
parameters.msg.ReadBoolean = function() return true end
patches['casino.request'](interface, parameters)
local stored = spent.count()
assert(tokens.count() == 0)
patches['casino.request'](interface, parameters)
assert(spent.count() == stored)
runTimers()
assert(tokens.count() == 0)
local outpost = { Item = { Submarine = {}, Prefab = item.Prefab } }
local untouched = {}
patches['casino.request'](outpost, untouched)
assert(not untouched.PreventExecution)
-- Losing spins retain all three final icons after the result sign times out.
Casino.roll = function() return { 'spade', 'queen', 'king' } end
tokens.add(token())
Casino.start(item, alice)
runTimers()
assert(item.Tags:find('casinoloss', 1, true) and not item.Tags:find('Rolling', 1, true))
runTimers()
for index, symbol in ipairs({ 'spade', 'queen', 'king' }) do
    assert(item.Tags:find('casinoreel' .. index .. '_' .. symbol, 1, true))
end

-- A broken chat API cannot leave a winning machine rolling or pay twice.
Casino.roll = function() return { 'seven', 'seven', 'seven' } end
Game.SendMessage = function() error('simulated chat failure') end
bank.Balance = 2600
local before = alice.Character.Wallet.Balance
tokens.add(token())
Casino.start(item, alice)
runTimers()
assert(alice.Character.Wallet.Balance == before + 2500 and bank.Balance == 100)
assert(container.AllowAccess and item.Tags:find('casinojackpot', 1, true))
assert(not item.Tags:find('Rolling', 1, true))
runTimers()
assert(not item.Tags:find('casinojackpot', 1, true))
assert(alice.Character.Wallet.Balance == before + 2500)
-- A full tray rejects spins without charging, moving tokens, or leaving the input locked.
spent.full = true
tokens.add(token())
local paidBefore = alice.Character.Wallet.Balance
Casino.start(item, alice)
assert(tokens.count() == 1 and container.AllowAccess)
runTimers()
assert(alice.Character.Wallet.Balance == paidBefore)
spent.full = false
Casino.start(item, alice)
assert(tokens.count() == 0)
runTimers()
assert(#removals == 0)
-- A retained token blocks another spin even after the animation has finished.
local retained = token()
spent.add(retained)
tokens.add(token())
local balanceBefore = alice.Character.Wallet.Balance
Casino.start(item, alice)
assert(tokens.count() == 1 and spent.count() == 1 and container.AllowAccess)
runTimers()
assert(alice.Character.Wallet.Balance == balanceBefore)
print('Server tests passed: one-token buffer, blocked unresolved deletion, no extra consumption, payouts and visuals.')
