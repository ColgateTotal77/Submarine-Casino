return function(Casino)
    -- Server generates reels and synchronized tags; suppress original cash-prize effects.
    Hook.Patch("casino.client.play", "Barotrauma.Items.Components.CustomInterface", "ButtonClicked",
        function(instance, parameters)
            if Casino.onSubmarine(instance.Item, "slotmachine") then parameters.PreventExecution = true end
        end, Hook.HookMethodType.Before)
end
