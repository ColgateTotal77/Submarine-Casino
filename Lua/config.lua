return {
    weights = { seven = 1, king = 2, queen = 2, spade = 2, heart = 2, diamond = 2, club = 2 },
    payouts = { seven = 2500, king = 1000, queen = 800, suit = 300, color = 150 },
    -- Convert this fraction of seven/kings/queens wins into 150-mark color wins.
    -- Preserves original win frequency with 97% return at the default weights/payouts.
    bigWinDowngrade = 0.3817560975609759,
    -- Experimental: free spent-token IDs only after every connected client confirms local deletion.
    deleteSpentTokens = true,
    debugVisuals = true,
    spinSeconds = 3,
    tokenPrice = 20,
}
