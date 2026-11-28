return function(Casino)
    local fabricatorType = "Barotrauma.Items.Components.Fabricator"
    LuaUserData.MakeFieldAccessible(Descriptors[fabricatorType], "fabricatedItem")
    LuaUserData.MakeFieldAccessible(Descriptors[fabricatorType], "user")
    LuaUserData.MakeMethodAccessible(Descriptors[fabricatorType], "CancelFabricating")
    local purchases = {}

    Hook.Patch("casino.purchase.before", fabricatorType, "Fabricate", function(instance, parameters)
        purchases[instance] = nil
        if not Casino.onSubmarine(instance.Item, "tokenexchange") then return end
        local recipe, user = instance.fabricatedItem, instance.user
        if not recipe or not user or recipe.TargetItem.Identifier.Value ~= "gamblingchip" then return end
        if user.Wallet.Balance < recipe.RequiredMoney then
            parameters.PreventExecution = true
            instance.CancelFabricating(nil)
            Casino.say("Casino tokens require personal funds. Bank funds cannot be used.")
            return
        end
        local bank = Casino.bank()
        purchases[instance] = { bank = bank, wallet = user.Wallet, price = recipe.RequiredMoney,
            bankBefore = bank.Balance, walletBefore = user.Wallet.Balance }
    end, Hook.HookMethodType.Before)

    Hook.Patch("casino.purchase.after", fabricatorType, "Fabricate", function(instance)
        local purchase = purchases[instance]
        purchases[instance] = nil
        if not purchase or Casino.bank() ~= purchase.bank then return end
        local charged = purchase.walletBefore - purchase.wallet.Balance
            + purchase.bankBefore - purchase.bank.Balance
        -- Failed/cancelled fabrication charges nothing. Funded purchases use the personal wallet.
        if charged == purchase.price and charged > 0 then purchase.bank.Give(charged) end
    end, Hook.HookMethodType.After)
    Hook.Add("roundEnd", "casino.purchases.clear", function() purchases = {} end)
end
