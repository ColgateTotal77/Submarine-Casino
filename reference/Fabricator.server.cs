using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Abilities;
using Barotrauma.Extensions;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace Barotrauma.Items.Components;

internal class Fabricator : Powered, IServerSerializable, INetSerializable, IClientSerializable
{
	private readonly struct EventData : IEventData
	{
		public readonly ulong ServerEventId;

		public readonly FabricatorState State;

		public EventData(ulong serverEventId, FabricatorState state)
		{
			ServerEventId = serverEventId;
			State = state;
		}
	}

	private enum FabricatorState
	{
		Active = 1,
		Paused = 2,
		Stopped = 0
	}

	public readonly record struct QualityResult(int Quality, bool HasRandomQuality, float PlusOnePercentage, float PlusTwoPercentage)
	{
		public bool HasRandomQualityRollChance
		{
			get
			{
				if (HasRandomQuality)
				{
					if (!(PlusOnePercentage > 0f))
					{
						return PlusTwoPercentage > 0f;
					}
					return true;
				}
				return false;
			}
		}

		public float TotalPlusOnePercentage => Math.Clamp(PlusOnePercentage * (100f - PlusTwoPercentage) / 100f, 0f, 100f);

		public float TotalPlusTwoPercentage => Math.Clamp(PlusOnePercentage * PlusTwoPercentage / 100f, 0f, 100f);

		public static readonly QualityResult Empty = new QualityResult(0, HasRandomQuality: true, 0f, 0f);

		public int RollQuality()
		{
			int num = 0;
			if (Roll(PlusOnePercentage))
			{
				num++;
				if (Roll(PlusTwoPercentage))
				{
					num++;
				}
			}
			return Quality + num;
			static bool Roll(float percentage)
			{
				return percentage >= (float)Rand.Range(0, 100);
			}
		}
	}

	private class AbilityFabricatorSkillGain : AbilityObject, IAbilityValue, IAbilitySkillIdentifier
	{
		public float Value { get; set; }

		public Identifier SkillIdentifier { get; set; }

		public AbilityFabricatorSkillGain(Identifier skillIdentifier, float skillAmount)
		{
			SkillIdentifier = skillIdentifier;
			Value = skillAmount;
		}
	}

	private class AbilityFabricationItemAmount : AbilityObject, IAbilityValue, IAbilityItemPrefab
	{
		public float Value { get; set; }

		public ItemPrefab ItemPrefab { get; set; }

		public AbilityFabricationItemAmount(ItemPrefab itemPrefab, float itemAmount)
		{
			ItemPrefab = itemPrefab;
			Value = itemAmount;
		}
	}

	internal sealed class AbilityFabricationItemIngredients : AbilityObject
	{
		public List<Item> Items { get; set; }

		public AbilityFabricationItemIngredients(List<Item> items)
		{
			Items = items;
		}
	}

	private ulong serverEventId;

	private ImmutableDictionary<uint, FabricationRecipe> fabricationRecipes;

	private const int MaxAmountToFabricate = 99;

	private FabricationRecipe fabricatedItem;

	private float timeUntilReady;

	private float requiredTime;

	private string savedFabricatedItem;

	private float savedTimeUntilReady;

	private float savedRequiredTime;

	private readonly Dictionary<Identifier, List<Item>> availableIngredients = new Dictionary<Identifier, List<Item>>();

	private const float RefreshIngredientsInterval = 1f;

	private float refreshIngredientsTimer;

	private bool hasPower;

	private Character user;

	private ItemContainer inputContainer;

	private ItemContainer outputContainer;

	private int amountToFabricate;

	private int amountRemaining;

	private const float TinkeringSpeedIncrease = 2.5f;

	private FabricatorState state;

	private float progressState;

	private readonly Dictionary<uint, int> fabricationLimits = new Dictionary<uint, int>();

	public Action<Item, Character> OnItemFabricated;

	public const int PlusOneQualityBonusThreshold = 50;

	public const int PlusTwoQualityBonusThreshold = 75;

	public const int PlusOneTarget = 100;

	public const int PlusTwoTarget = 125;

	public const float PlusOneLerp = 0.2f;

	public const float PlusTwoLerp = 0.4f;

	private readonly HashSet<Item> usedIngredients = new HashSet<Item>();

	private readonly Dictionary<ItemPrefab, int> ingredientFlexibilityCache = new Dictionary<ItemPrefab, int>();

	private readonly HashSet<Inventory> linkedInventories = new HashSet<Inventory>();

	[Editable(MinValueFloat = 0.1f, MaxValueFloat = 1000f)]
	[Serialize(1f, IsPropertySaveable.Yes, "", "", false)]
	public float FabricationSpeed { get; set; }

	[Serialize(1f, IsPropertySaveable.Yes, "", "", false)]
	public float SkillRequirementMultiplier { get; set; }

	[Serialize(1, IsPropertySaveable.Yes, "", "", false)]
	public int AmountToFabricate
	{
		get
		{
			return amountToFabricate;
		}
		set
		{
			amountToFabricate = MathHelper.Clamp(value, 1, 99);
		}
	}

	private FabricatorState State
	{
		get
		{
			return state;
		}
		set
		{
			if (state != value)
			{
				state = value;
				serverEventId++;
				item.CreateServerEvent(this);
			}
		}
	}

	public ItemContainer InputContainer => inputContainer;

	public ItemContainer OutputContainer => outputContainer;

	public void ServerEventRead(IReadMessage msg, Client c)
	{
		uint num = msg.ReadUInt32();
		int num2 = msg.ReadRangedInteger(1, 99);
		item.CreateServerEvent(this);
		if (item.CanClientAccess(c))
		{
			AmountToFabricate = num2;
			if (num == 0)
			{
				CancelFabricating(c.Character);
			}
			else if ((fabricatedItem == null || fabricatedItem.RecipeHash != num) && num != 0)
			{
				amountRemaining = AmountToFabricate;
				StartFabricating(fabricationRecipes[num], c.Character);
			}
		}
	}

	public override IEventData ServerGetEventData()
	{
		return new EventData(serverEventId, State);
	}

	public override bool ValidateEventData(NetEntityEvent.IData data)
	{
		EventData componentData;
		return TryExtractEventData<EventData>(data, out componentData);
	}

	public void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData extraData = null)
	{
		msg.WriteByte((byte)ExtractEventData<EventData>(extraData).State);
		msg.WriteRangedInteger(AmountToFabricate, 0, 99);
		msg.WriteRangedInteger(amountRemaining, 0, 99);
		msg.WriteSingle(timeUntilReady);
		uint val = fabricatedItem?.RecipeHash ?? 0;
		msg.WriteUInt32(val);
		ushort val2 = (ushort)((fabricatedItem != null && user != null) ? user.ID : 0);
		msg.WriteUInt16(val2);
		IEnumerable<KeyValuePair<uint, int>> enumerable = fabricationLimits.Where((KeyValuePair<uint, int> kvp) => kvp.Value <= 0);
		msg.WriteUInt16((ushort)enumerable.Count());
		foreach (KeyValuePair<uint, int> item in enumerable)
		{
			msg.WriteUInt32(item.Key);
		}
	}

	public Fabricator(Item item, ContentXElement element)
		: base(item, element)
	{
		foreach (ContentXElement item2 in element.Elements())
		{
			if (item2.Name.ToString().Equals("fabricableitem", StringComparison.OrdinalIgnoreCase))
			{
				DebugConsole.ThrowError("Error in item " + item.Name + "! Fabrication recipes should be defined in the craftable item's xml, not in the fabricator.", null, element.ContentPackage);
				break;
			}
		}
		Dictionary<uint, FabricationRecipe> dictionary = new Dictionary<uint, FabricationRecipe>();
		foreach (ItemPrefab prefab in ItemPrefab.Prefabs)
		{
			foreach (FabricationRecipe value2 in prefab.FabricationRecipes.Values)
			{
				if (value2.SuitableFabricatorIdentifiers.Length > 0 && !value2.SuitableFabricatorIdentifiers.Any((Identifier i) => item.Prefab.Identifier == i || item.HasTag(i)))
				{
					continue;
				}
				ContentPackage parentModPackageOrThisPackage = prefab.GetParentModPackageOrThisPackage();
				bool flag = false;
				ImmutableArray<FabricationRecipe.RequiredItem>.Enumerator enumerator4 = value2.RequiredItems.GetEnumerator();
				while (enumerator4.MoveNext())
				{
					FabricationRecipe.RequiredItem current4 = enumerator4.Current;
					if (current4.ItemPrefabs.None())
					{
						DebugConsole.ThrowError($"Error in the fabrication recipe for \"{prefab.Name}\". Could not find the ingredient \"{current4}\".", null, parentModPackageOrThisPackage);
						flag = true;
					}
				}
				if (flag)
				{
					continue;
				}
				if (dictionary.TryGetValue(value2.RecipeHash, out var value))
				{
					DebugConsole.ThrowError($"Error in the fabrication recipe for \"{prefab.Name}\". Duplicate recipe in \"{value.TargetItem.Identifier}\".", null, parentModPackageOrThisPackage);
				}
				else
				{
					dictionary.Add(value2.RecipeHash, value2);
					if (value2.FabricationLimitMax >= 0)
					{
						fabricationLimits.Add(value2.RecipeHash, Rand.Range(value2.FabricationLimitMin, value2.FabricationLimitMax + 1));
					}
				}
			}
		}
		fabricationRecipes = dictionary.ToImmutableDictionary();
		state = FabricatorState.Stopped;
	}

	public override void OnItemLoaded()
	{
		base.OnItemLoaded();
		List<ItemContainer> list = item.GetComponents<ItemContainer>().ToList();
		if (list.Count < 2)
		{
			DebugConsole.ThrowError("Error in item \"" + item.Name + "\": Fabricators must have two ItemContainer components!");
			return;
		}
		inputContainer = list[0];
		outputContainer = list[1];
		foreach (FabricationRecipe value in fabricationRecipes.Values)
		{
			if (value.RequiredItems.Length > inputContainer.Capacity)
			{
				DebugConsole.ThrowErrorLocalized("Error in item \"" + item.Name + "\": There's not enough room in the input inventory for the ingredients of \"" + value.TargetItem.Name + "\"!");
			}
		}
	}

	public override bool Select(Character character)
	{
		return base.Select(character);
	}

	public override bool Pick(Character picker)
	{
		return picker != null;
	}

	public void RemoveFabricationRecipes(IEnumerable<Identifier> allowedIdentifiers)
	{
		fabricationRecipes = fabricationRecipes.Where((KeyValuePair<uint, FabricationRecipe> kvp) => allowedIdentifiers.Contains(kvp.Value.TargetItemPrefabIdentifier)).ToImmutableDictionary();
	}

	private void StartFabricating(FabricationRecipe selectedItem, Character user, bool addToServerLog = true)
	{
		if (selectedItem == null || !outputContainer.Inventory.CanProbablyBePut(selectedItem.TargetItem, selectedItem.OutCondition * selectedItem.TargetItem.Health))
		{
			return;
		}
		IsActive = true;
		this.user = user;
		fabricatedItem = selectedItem;
		RefreshAvailableIngredients();
		if (GameMain.NetworkMember == null || !GameMain.NetworkMember.IsClient)
		{
			MoveIngredientsToInputContainer(selectedItem);
		}
		requiredTime = GetRequiredTime(fabricatedItem, user);
		timeUntilReady = requiredTime;
		inputContainer.Inventory.Locked = true;
		outputContainer.Inventory.Locked = true;
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember == null || networkMember.IsServer)
		{
			State = FabricatorState.Active;
		}
		if (user != null && addToServerLog && selectedItem.RequiredMoney == 0)
		{
			if (selectedItem.RequiredMoney > 0)
			{
				GameServer.Log($"{GameServer.CharacterLogName(user)} bought {selectedItem.DisplayName.Value} for {selectedItem.RequiredMoney} mk from {item.Name}", ServerLog.MessageType.Money);
			}
			else
			{
				GameServer.Log($"{GameServer.CharacterLogName(user)} started fabricating {selectedItem.DisplayName.Value} in {item.Name}", ServerLog.MessageType.ItemInteraction);
			}
		}
	}

	private void CancelFabricating(Character user = null)
	{
		IsActive = false;
		this.user = null;
		currPowerConsumption = 0f;
		progressState = 0f;
		timeUntilReady = 0f;
		inputContainer.Inventory.Locked = false;
		outputContainer.Inventory.Locked = false;
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember == null || networkMember.IsServer)
		{
			State = FabricatorState.Stopped;
		}
		if (fabricatedItem != null)
		{
			if (user != null)
			{
				GameServer.Log(GameServer.CharacterLogName(user) + " cancelled the fabrication of " + fabricatedItem.DisplayName.Value + " in " + item.Name, ServerLog.MessageType.ItemInteraction);
			}
			fabricatedItem = null;
		}
	}

	public override void Update(float deltaTime, Camera cam)
	{
		if (refreshIngredientsTimer <= 0f)
		{
			RefreshAvailableIngredients();
			refreshIngredientsTimer = 1f;
		}
		refreshIngredientsTimer -= deltaTime;
		bool flag = GameMain.NetworkMember?.IsClient ?? false;
		if (!flag && (fabricatedItem == null || !CanBeFabricated(fabricatedItem, availableIngredients, user)))
		{
			CancelFabricating();
			return;
		}
		progressState = ((fabricatedItem == null) ? 0f : ((requiredTime - timeUntilReady) / requiredTime));
		if (flag)
		{
			hasPower = State != FabricatorState.Paused;
			if (!hasPower)
			{
				return;
			}
		}
		else
		{
			hasPower = HasPower;
			if (!hasPower)
			{
				State = FabricatorState.Paused;
				return;
			}
			State = FabricatorState.Active;
		}
		float num = 0f;
		Repairable component = item.GetComponent<Repairable>();
		if (component != null)
		{
			component.LastActiveTime = (float)Timing.TotalTime + 10f;
			if (component.IsTinkering)
			{
				num = component.TinkeringStrength;
			}
		}
		ApplyStatusEffects(ActionType.OnActive, deltaTime);
		float num2 = 1f + num * 2.5f;
		timeUntilReady -= deltaTime * num2 * Math.Min((powerConsumption <= 0f) ? 1f : base.Voltage, 2f);
		if (timeUntilReady <= 0f)
		{
			Fabricate();
		}
	}

	private Client GetUsingClient()
	{
		return GameMain.Server.ConnectedClients.Find((Client c) => c.Character == user);
	}

	private void Fabricate()
	{
		RefreshAvailableIngredients();
		if (fabricatedItem == null || !CanBeFabricated(fabricatedItem, availableIngredients, user))
		{
			CancelFabricating();
			return;
		}
		if (fabricatedItem.RequiredMoney > 0)
		{
			if (user == null)
			{
				return;
			}
			if (GameMain.GameSession?.GameMode is MultiPlayerCampaign multiPlayerCampaign)
			{
				Client usingClient = GetUsingClient();
				if (usingClient != null)
				{
					multiPlayerCampaign.TryPurchase(usingClient, fabricatedItem.RequiredMoney);
				}
				else
				{
					user.Wallet.Deduct(fabricatedItem.RequiredMoney);
				}
			}
			else if (GameMain.GameSession?.GameMode is CampaignMode campaignMode)
			{
				campaignMode.Bank.Deduct(fabricatedItem.RequiredMoney);
			}
		}
		bool ingredientsStolen = false;
		bool ingredientsAllowStealing = true;
		if (GameMain.NetworkMember != null && !GameMain.NetworkMember.IsServer)
		{
			return;
		}
		List<Item> list = new List<Item>();
		IEnumerable<Item> sortedSuitableIngredients = GetSortedSuitableIngredients();
		ImmutableArray<FabricationRecipe.RequiredItem>.Enumerator enumerator = fabricatedItem.RequiredItems.GetEnumerator();
		while (enumerator.MoveNext())
		{
			FabricationRecipe.RequiredItem current = enumerator.Current;
			for (int i = 0; i < current.Amount; i++)
			{
				foreach (Item item in sortedSuitableIngredients)
				{
					if (!current.MatchesItem(item) || list.Contains(item))
					{
						continue;
					}
					ingredientsStolen |= item.StolenDuringRound;
					if (!item.AllowStealing)
					{
						ingredientsAllowStealing = false;
					}
					if (current.UseCondition && item.ConditionPercentage - current.MinCondition * 100f > 0f)
					{
						item.Condition -= item.Prefab.Health * current.MinCondition;
						break;
					}
					if (item.OwnInventory != null)
					{
						foreach (Item item2 in item.OwnInventory.AllItemsMod)
						{
							ItemContainer component = item.GetComponent<ItemContainer>();
							if (component != null && component.RemoveContainedItemsOnDeconstruct)
							{
								Entity.Spawner.AddItemToRemoveQueue(item2);
							}
							else
							{
								item2.Drop(null);
							}
						}
					}
					list.Add(item);
					break;
				}
			}
		}
		AbilityFabricationItemIngredients abilityFabricationItemIngredients = new AbilityFabricationItemIngredients(list);
		user?.CheckTalents(AbilityEffectType.OnItemFabricatedIngredients, abilityFabricationItemIngredients);
		foreach (Item item3 in abilityFabricationItemIngredients.Items)
		{
			Entity.Spawner.AddItemToRemoveQueue(item3);
			inputContainer.Inventory.RemoveItem(item3);
		}
		int num = outputContainer.Inventory.HowManyCanBePut(fabricatedItem.TargetItem, fabricatedItem.OutCondition * fabricatedItem.TargetItem.Health);
		AbilityFabricationItemAmount abilityFabricationItemAmount = new AbilityFabricationItemAmount(fabricatedItem.TargetItem, fabricatedItem.Amount);
		int quality = 0;
		if (fabricatedItem.Quality.HasValue)
		{
			quality = fabricatedItem.Quality.Value;
		}
		else if (user?.Info != null)
		{
			foreach (Character item4 in Character.GetFriendlyCrew(user))
			{
				item4.CheckTalents(AbilityEffectType.OnAllyItemFabricatedAmount, abilityFabricationItemAmount);
			}
			user.CheckTalents(AbilityEffectType.OnItemFabricatedAmount, abilityFabricationItemAmount);
			quality = ((fabricatedItem.TargetItem.MaxStackSize > 1) ? GetFabricatedItemQuality(fabricatedItem, user).Quality : GetFabricatedItemQuality(fabricatedItem, user).RollQuality());
		}
		int num2 = (int)abilityFabricationItemAmount.Value;
		if (fabricationLimits.ContainsKey(fabricatedItem.RecipeHash))
		{
			if (num2 > fabricationLimits[fabricatedItem.RecipeHash])
			{
				num2 = fabricationLimits[fabricatedItem.RecipeHash];
				fabricationLimits[fabricatedItem.RecipeHash] = 0;
			}
			else
			{
				fabricationLimits[fabricatedItem.RecipeHash] -= num2;
			}
		}
		Character tempUser = user;
		for (int j = 0; j < num2; j++)
		{
			float outCondition = fabricatedItem.OutCondition;
			if (fabricatedItem.TargetItem.ContentPackage == ContentPackageManager.VanillaCorePackage && Rand.Range(0f, 1f) < 0.05f)
			{
				GameAnalyticsManager.AddDesignEvent("ItemFabricated:" + (GameMain.GameSession?.GameMode?.Preset.Identifier.Value ?? "none") + ":" + fabricatedItem.TargetItem.Identifier);
			}
			InvSlotType invSlot = fabricatedItem.MoveToSlot;
			if (j < num)
			{
				Entity.Spawner.AddItemToSpawnQueue(fabricatedItem.TargetItem, outputContainer.Inventory, fabricatedItem.TargetItem.Health * outCondition, quality, delegate(Item spawnedItem)
				{
					onItemSpawned(spawnedItem, tempUser, invSlot);
					spawnedItem.Quality = quality;
					spawnedItem.StolenDuringRound = ingredientsStolen;
					spawnedItem.AllowStealing = ingredientsAllowStealing;
					spawnedItem.Condition = spawnedItem.MaxCondition * outCondition;
				});
			}
			else
			{
				Entity.Spawner.AddItemToSpawnQueue(fabricatedItem.TargetItem, base.item.Position, base.item.Submarine, fabricatedItem.TargetItem.Health * outCondition, quality, delegate(Item spawnedItem)
				{
					onItemSpawned(spawnedItem, tempUser, invSlot);
					spawnedItem.Quality = quality;
					spawnedItem.StolenDuringRound = ingredientsStolen;
					spawnedItem.AllowStealing = ingredientsAllowStealing;
					spawnedItem.Condition = spawnedItem.MaxCondition * outCondition;
				});
			}
		}
		if (user?.Info != null && !user.Removed)
		{
			ImmutableArray<Skill>.Enumerator enumerator6 = fabricatedItem.RequiredSkills.GetEnumerator();
			while (enumerator6.MoveNext())
			{
				Skill current6 = enumerator6.Current;
				float skillAmount = current6.Level * SkillSettings.Current.SkillIncreasePerFabricatorRequiredSkill;
				AbilityFabricatorSkillGain abilityFabricatorSkillGain = new AbilityFabricatorSkillGain(current6.Identifier, skillAmount);
				user.CheckTalents(AbilityEffectType.OnItemFabricationSkillGain, abilityFabricatorSkillGain);
				user.Info.ApplySkillGain(current6.Identifier, abilityFabricatorSkillGain.Value);
			}
		}
		FabricationRecipe fabricationRecipe = fabricatedItem;
		Character character = user;
		CancelFabricating();
		amountRemaining--;
		if (amountRemaining > 0 && CanBeFabricated(fabricationRecipe, availableIngredients, character))
		{
			StartFabricating(fabricationRecipe, character, addToServerLog: false);
		}
		void onItemSpawned(Item spawnedItem, Character user, InvSlotType slot)
		{
			CharacterTeamType characterTeamType = CharacterTeamType.None;
			if (user != null)
			{
				characterTeamType = user.TeamID;
			}
			else if (base.item.Submarine != null)
			{
				characterTeamType = base.item.Submarine.TeamID;
			}
			if (characterTeamType != CharacterTeamType.None)
			{
				foreach (WifiComponent component2 in spawnedItem.GetComponents<WifiComponent>())
				{
					component2.TeamID = characterTeamType;
				}
			}
			if (slot != InvSlotType.None)
			{
				user?.Inventory.TryPutItem(spawnedItem, user, slot.ToEnumerable());
			}
			OnItemFabricated?.Invoke(spawnedItem, user);
		}
	}

	public override float GetCurrentPowerConsumption(Connection connection = null)
	{
		if (connection != powerIn || !IsActive)
		{
			return 0f;
		}
		currPowerConsumption = base.PowerConsumption;
		item.GetComponent<Repairable>()?.AdjustPowerConsumption(ref currPowerConsumption);
		return currPowerConsumption;
	}

	public static float CalculateBonusRollPercentage(float skillLevel, float target)
	{
		return Math.Clamp((skillLevel - target) / (100f - target) * 100f, 0f, 100f);
	}

	private static QualityResult GetFabricatedItemQuality(FabricationRecipe fabricatedItem, Character user)
	{
		if (user?.Info == null)
		{
			return QualityResult.Empty;
		}
		if (fabricatedItem.TargetItem.ConfigElement.GetChildElement("Quality") == (ContentXElement)null)
		{
			return QualityResult.Empty;
		}
		int num = 0;
		float num2 = 0f;
		num2 += user.GetStatValue(StatTypes.IncreaseFabricationQuality, includeSaved: false);
		foreach (Identifier tag in fabricatedItem.TargetItem.Tags)
		{
			num2 += user.Info.GetSavedStatValue(StatTypes.IncreaseFabricationQuality, tag);
		}
		if (!fabricatedItem.TargetItem.Tags.Contains(fabricatedItem.TargetItem.Identifier))
		{
			num2 += user.Info.GetSavedStatValue(StatTypes.IncreaseFabricationQuality, fabricatedItem.TargetItem.Identifier);
		}
		num = (int)num2;
		Option.UnspecifiedNone _ = Option.None;
		Option<float> original = _;
		_ = Option.None;
		Option<float> original2 = _;
		ImmutableArray<Skill>.Enumerator enumerator2 = fabricatedItem.RequiredSkills.GetEnumerator();
		while (enumerator2.MoveNext())
		{
			Skill current2 = enumerator2.Current;
			float skillLevel = user.GetSkillLevel(current2.Identifier);
			if (!(skillLevel >= 50f))
			{
				break;
			}
			float bonusChance = CalculateBonusRollPercentage(skillLevel, MathHelper.Lerp(current2.Level, 100f, 0.2f));
			original = OverrideChanceIfLess(original, bonusChance);
			if (!(skillLevel >= 75f))
			{
				break;
			}
			float bonusChance2 = CalculateBonusRollPercentage(skillLevel, MathHelper.Lerp(current2.Level, 125f, 0.4f));
			original2 = OverrideChanceIfLess(original2, bonusChance2);
		}
		bool flag = fabricatedItem.TargetItem.MaxStackSize <= 1;
		float num3 = original.Match((float f) => f, () => 0f);
		float num4 = original2.Match((float f) => f, () => 0f);
		if (!flag && num3 > 0f)
		{
			num++;
			if (num4 > 0f)
			{
				num++;
			}
		}
		return new QualityResult(num, flag, num3, num4);
		static Option<float> OverrideChanceIfLess(Option<float> result, float num5)
		{
			if (result.TryUnwrap(out var outValue))
			{
				if (!(outValue > num5))
				{
					return result;
				}
				return Option.Some(num5);
			}
			return Option.Some(num5);
		}
	}

	private static bool AnyOneHasRecipeForItem(Character user, ItemPrefab item)
	{
		GameMode gameMode = GameMain.GameSession?.GameMode;
		CharacterType type = ((gameMode == null || !gameMode.IsSinglePlayer) ? CharacterType.Bot : CharacterType.Both);
		if (user == null || !user.HasRecipeForItem(item.Identifier))
		{
			return GameSession.GetSessionCrewCharacters(type).Any((Character c) => c.HasRecipeForItem(item.Identifier));
		}
		return true;
	}

	public bool MissingRequiredRecipe(FabricationRecipe fabricableItem, Character character)
	{
		if (fabricableItem.RequiresRecipe)
		{
			if (character == null)
			{
				return false;
			}
			if (!AnyOneHasRecipeForItem(character, fabricableItem.TargetItem))
			{
				return true;
			}
		}
		return false;
	}

	private bool CanBeFabricated(FabricationRecipe fabricableItem, IReadOnlyDictionary<Identifier, List<Item>> availableIngredients, Character character)
	{
		if (fabricableItem == null)
		{
			return false;
		}
		if (MissingRequiredRecipe(fabricableItem, character))
		{
			return false;
		}
		if (fabricableItem.HideForNonTraitors && (character == null || !character.IsTraitor))
		{
			return false;
		}
		if (fabricableItem.RequiredMoney > 0)
		{
			GameMode gameMode = GameMain.GameSession?.GameMode;
			if (!(gameMode is MultiPlayerCampaign multiPlayerCampaign))
			{
				if (!(gameMode is CampaignMode campaignMode))
				{
					return false;
				}
				if (campaignMode.Bank.Balance < fabricableItem.RequiredMoney)
				{
					return false;
				}
			}
			else if (!multiPlayerCampaign.CanAfford(fabricableItem.RequiredMoney, GetUsingClient()))
			{
				return false;
			}
		}
		if (fabricationLimits.TryGetValue(fabricableItem.RecipeHash, out var value) && value <= 0)
		{
			return false;
		}
		usedIngredients.Clear();
		ingredientFlexibilityCache.Clear();
		foreach (ItemPrefab prefab in fabricableItem.RequiredItems.SelectMany((FabricationRecipe.RequiredItem r) => r.ItemPrefabs))
		{
			ingredientFlexibilityCache[prefab] = fabricableItem.RequiredItems.Count((FabricationRecipe.RequiredItem r) => r.ItemPrefabs.Contains(prefab));
		}
		return fabricableItem.RequiredItems.OrderBy((FabricationRecipe.RequiredItem r) => r.ItemPrefabs.Count()).ThenByDescending((FabricationRecipe.RequiredItem requiredItem) => requiredItem.Amount).All(delegate(FabricationRecipe.RequiredItem requiredItem)
		{
			int num = 0;
			foreach (ItemPrefab item in requiredItem.ItemPrefabs.OrderBy(GetItemFlexibility).ThenByDescending(GetAvailableItemsCount))
			{
				if (availableIngredients.TryGetValue(item.Identifier, out var value2))
				{
					foreach (Item item2 in value2)
					{
						if (!usedIngredients.Contains(item2))
						{
							if (requiredItem.IsConditionSuitable(item2.ConditionPercentage))
							{
								usedIngredients.Add(item2);
								num++;
							}
							if (num >= requiredItem.Amount)
							{
								return true;
							}
						}
					}
				}
			}
			return false;
		});
		int GetAvailableItemsCount(ItemPrefab itemPrefab)
		{
			if (!availableIngredients.TryGetValue(itemPrefab.Identifier, out var value2))
			{
				return 0;
			}
			return value2.Count;
		}
		int GetItemFlexibility(ItemPrefab itemPrefab)
		{
			return ingredientFlexibilityCache[itemPrefab];
		}
	}

	private float GetRequiredTime(FabricationRecipe fabricableItem, Character user)
	{
		float num = FabricationDegreeOfSuccess(user, fabricableItem.RequiredSkills);
		float value = ((num < 0.5f) ? (num * num) : (num * 2f));
		float num2 = fabricableItem.RequiredTime / item.StatManager.GetAdjustedValueMultiplicative(ItemTalentStats.FabricationSpeed, FabricationSpeed) / MathHelper.Clamp(value, 0.01f, 2f);
		CharacterInfo info = user?.Info;
		if (info != null)
		{
			ItemPrefab targetItem = fabricableItem.TargetItem;
			if (targetItem != null)
			{
				num2 /= 1f + targetItem.Tags.Sum((Identifier tag) => info.GetSavedStatValue(StatTypes.FabricationSpeed, tag));
			}
		}
		return num2;
	}

	public float FabricationDegreeOfSuccess(Character character, ImmutableArray<Skill> skills)
	{
		if (skills.Length == 0)
		{
			return 0.5f;
		}
		if (character == null)
		{
			return 0f;
		}
		float num = 1f;
		ImmutableArray<Skill>.Enumerator enumerator = skills.GetEnumerator();
		while (enumerator.MoveNext())
		{
			Skill current = enumerator.Current;
			float skillLevel = character.GetSkillLevel(current.Identifier);
			num = Math.Min(num, (skillLevel - current.Level * SkillRequirementMultiplier + 100f) / 2f / 100f);
		}
		return num;
	}

	public override float GetSkillMultiplier()
	{
		return SkillRequirementMultiplier;
	}

	private void RefreshAvailableIngredients()
	{
		Character character = user;
		linkedInventories.Clear();
		List<Item> list = new List<Item>();
		list.AddRange(inputContainer.Inventory.AllItems);
		foreach (MapEntity item2 in base.item.linkedTo)
		{
			if (!(item2 is Item item))
			{
				continue;
			}
			ItemContainer component = item.GetComponent<ItemContainer>();
			if (component != null && (character == null || component.HasRequiredItems(character, addMessage: false)))
			{
				Deconstructor component2 = item.GetComponent<Deconstructor>();
				if (component2 != null)
				{
					component = component2.OutputContainer;
				}
				linkedInventories.Add(component.Inventory);
				list.AddRange(component.Inventory.AllItems);
			}
		}
		for (int i = 0; i < list.Count; i++)
		{
			ItemContainer component3 = list[i].GetComponent<ItemContainer>();
			if (component3 != null)
			{
				list.AddRange(component3.Inventory.AllItems);
			}
		}
		if (character?.Inventory != null && character.SelectedItem == base.item)
		{
			list.AddRange(character.Inventory.AllItems);
			linkedInventories.Add(character.Inventory);
		}
		foreach (Character character2 in Character.CharacterList)
		{
			if (character2.SelectedItem != null && character2.Inventory != null && linkedInventories.Contains(character2.SelectedItem.OwnInventory) && !linkedInventories.Contains(character2.Inventory))
			{
				list.AddRange(character2.Inventory.AllItems);
				linkedInventories.Add(character2.Inventory);
			}
		}
		availableIngredients.Clear();
		foreach (Item item3 in list)
		{
			Identifier identifier = item3.Prefab.Identifier;
			if (!availableIngredients.ContainsKey(identifier))
			{
				availableIngredients[identifier] = new List<Item>(list.Count);
			}
			availableIngredients[identifier].Add(item3);
		}
		foreach (Identifier key in availableIngredients.Keys)
		{
			availableIngredients[key] = SortIngredients(availableIngredients[key]).ToList();
		}
	}

	private IEnumerable<Item> SortIngredients(IEnumerable<Item> items)
	{
		return items.OrderByDescending(getIngredientContainerPriority).ThenBy((Item it) => it.Prefab.DefaultPrice?.Price ?? 0).ThenBy((Item it) => (!MathUtils.IsValid(it.Condition)) ? 0f : it.Condition)
			.ThenByDescending((Item it) => it.ParentInventory?.FindIndex(it) ?? 0);
		int getIngredientContainerPriority(Item item)
		{
			if (item.ParentInventory == InputContainer.Inventory)
			{
				return 3;
			}
			if (item.ParentInventory is CharacterInventory)
			{
				return 2;
			}
			return 1;
		}
	}

	private IEnumerable<Item> GetSortedSuitableIngredients()
	{
		List<Item> list = new List<Item>();
		ImmutableArray<FabricationRecipe.RequiredItem>.Enumerator enumerator = fabricatedItem.RequiredItems.GetEnumerator();
		while (enumerator.MoveNext())
		{
			FabricationRecipe.RequiredItem requiredItem = enumerator.Current;
			foreach (ItemPrefab itemPrefab in requiredItem.ItemPrefabs)
			{
				if (availableIngredients.ContainsKey(itemPrefab.Identifier))
				{
					List<Item> source = availableIngredients[itemPrefab.Identifier];
					list.AddRange(source.Where((Item potentialItem) => requiredItem.IsConditionSuitable(potentialItem.ConditionPercentage)));
				}
			}
		}
		return SortIngredients(list);
	}

	private void MoveIngredientsToInputContainer(FabricationRecipe targetItem)
	{
		List<Item> chosenIngredients = new List<Item>();
		IEnumerable<Item> sortedSuitableIngredients = GetSortedSuitableIngredients();
		ImmutableArray<FabricationRecipe.RequiredItem>.Enumerator enumerator = targetItem.RequiredItems.GetEnumerator();
		while (enumerator.MoveNext())
		{
			FabricationRecipe.RequiredItem current = enumerator.Current;
			for (int i = 0; i < current.Amount; i++)
			{
				foreach (Item item in sortedSuitableIngredients)
				{
					if (!current.MatchesItem(item) || chosenIngredients.Contains(item))
					{
						continue;
					}
					if (item.ParentInventory != inputContainer.Inventory)
					{
						if (!inputContainer.Inventory.CanBePut(item))
						{
							inputContainer.Inventory.AllItems.FirstOrDefault((Item it) => !chosenIngredients.Contains(it))?.Drop(null);
						}
						inputContainer.Inventory.TryPutItem(item, null);
					}
					chosenIngredients.Add(item);
					break;
				}
			}
		}
		RefreshAvailableIngredients();
	}

	public override XElement Save(XElement parentElement)
	{
		XElement xElement = base.Save(parentElement);
		if (fabricatedItem != null)
		{
			xElement.Add(new XAttribute("fabricateditemidentifier", fabricatedItem.TargetItem.Identifier));
			xElement.Add(new XAttribute("savedtimeuntilready", timeUntilReady.ToString("G", CultureInfo.InvariantCulture)));
			xElement.Add(new XAttribute("savedrequiredtime", requiredTime.ToString("G", CultureInfo.InvariantCulture)));
		}
		return xElement;
	}

	public override void Load(ContentXElement componentElement, bool usePrefabValues, IdRemap idRemap, bool isItemSwap)
	{
		base.Load(componentElement, usePrefabValues, idRemap, isItemSwap);
		savedFabricatedItem = componentElement.GetAttributeString("fabricateditemidentifier", "");
		savedTimeUntilReady = componentElement.GetAttributeFloat("savedtimeuntilready", 0f);
		savedRequiredTime = componentElement.GetAttributeFloat("savedrequiredtime", 0f);
	}

	public override void OnMapLoaded()
	{
		if (!string.IsNullOrEmpty(savedFabricatedItem))
		{
			inputContainer?.OnMapLoaded();
			outputContainer?.OnMapLoaded();
			FabricationRecipe fabricationRecipe = fabricationRecipes.Values.FirstOrDefault((FabricationRecipe r) => r.TargetItem.Identifier == savedFabricatedItem);
			if (fabricationRecipe == null)
			{
				DebugConsole.ThrowError("Error while loading a fabricator. Can't continue fabricating \"" + savedFabricatedItem + "\" (matching recipe not found).");
			}
			else
			{
				StartFabricating(fabricationRecipe, null);
				timeUntilReady = savedTimeUntilReady;
				requiredTime = savedRequiredTime;
			}
			savedFabricatedItem = null;
		}
	}

	protected override void RemoveComponentSpecific()
	{
		base.RemoveComponentSpecific();
		OnItemFabricated = null;
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
