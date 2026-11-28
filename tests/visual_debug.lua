local hooks, logs, now = {}, {}, 0
local originalPrint = print
print = function(text) logs[#logs + 1] = text end
Hook = { Add = function(_, name, callback) hooks[name] = callback end }
Timer = { GetTime = function() return now end }
Submarine = { MainSub = {} }
local item = { ID = 459, Tags = 'slotmachine,Rolling,casinomanaged', Submarine = Submarine.MainSub,
    Prefab = { Identifier = { Value = 'slotmachine' }, ContentPackage = { Name = 'Submarine Casino' } } }
Item = { ItemList = function(_, previous) if not previous then return item end end }
local config = { debugVisuals = true, spinSeconds = 3 }
dofile('Lua/Client/visual_debug.lua')({ config = config })
local function tick(time)
    now = time
    local before = item.Tags
    hooks['casino.visual.debug']()
    assert(item.Tags == before, 'Diagnostics must never modify tags')
end
tick(0)
assert(logs[#logs]:find('rolling=true', 1, true))
local count = #logs
item.Tags = 'casinomanaged, slotmachine, rolling'
tick(0.2)
assert(#logs == count, 'Tag ordering must not create false transitions')
item.Tags = item.Tags .. ',casinoreel1_king'
tick(1)
assert(logs[#logs]:find('casinoreel1_king', 1, true))
tick(4.2)
assert(logs[#logs]:find('prolonged animation', 1, true))
count = #logs
tick(4.4)
assert(#logs == count, 'Prolonged warning should fire once per rolling interval')
item.Tags = 'casinomanaged,casinoreel1_king,casinoloss'
tick(5)
assert(logs[#logs]:find('rolling=false', 1, true) and logs[#logs]:find('casinoloss', 1, true))
item.Removed = true
tick(6)
count = #logs
tick(7)
assert(#logs == count)
hooks['casino.visual.debug.reset']()
config.debugVisuals = false
hooks = {}
dofile('Lua/Client/visual_debug.lua')({ config = config })
assert(next(hooks) == nil)
print = originalPrint
print('Visual diagnostic tests passed: transitions, delay warning, ordering, no mutation, opt-out.')
