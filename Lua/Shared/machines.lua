return function(Casino)
    function Casino.bank()
        local session = Game.GameSession
        return session and session.Campaign and session.Campaign.Bank
    end

    function Casino.onSubmarine(item, identifier)
        return Game.IsMultiplayer and Casino.bank() ~= nil and Submarine.MainSub ~= nil
            and item.Submarine == Submarine.MainSub and item.Prefab.Identifier.Value == identifier
    end

    function Casino.containers(item)
        local containers = {}
        for component in item.Components do
            if LuaUserData.IsTargetType(component, "Barotrauma.Items.Components.ItemContainer") then
                containers[#containers + 1] = component
            end
        end
        return containers
    end
end
