using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Extensions;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Barotrauma.Items.Components;

internal class ItemContainer : ItemComponent, IDrawableComponent
{
	private readonly record struct ActiveContainedItem(Item Item, StatusEffect StatusEffect, bool ExcludeBroken, bool ExcludeFullCondition, bool BlameEquipperForDeath);

	private readonly record struct ContainedItem(Item Item, bool Hide, Vector2? ItemPos, float Rotation);

	private class SlotRestrictions
	{
		public int MaxStackSize;

		public List<RelatedItem> ContainableItems;

		public readonly bool AutoInject;

		public SlotRestrictions(int maxStackSize, List<RelatedItem> containableItems, bool autoInject)
		{
			MaxStackSize = maxStackSize;
			ContainableItems = containableItems;
			AutoInject = autoInject;
		}

		public bool MatchesItem(Item item)
		{
			if (ContainableItems != null && ContainableItems.Count != 0)
			{
				return ContainableItems.Any((RelatedItem c) => c.MatchesItem(item));
			}
			return true;
		}

		public bool MatchesItem(ItemPrefab itemPrefab)
		{
			if (ContainableItems != null && ContainableItems.Count != 0)
			{
				return ContainableItems.Any((RelatedItem c) => c.MatchesItem(itemPrefab));
			}
			return true;
		}

		public bool MatchesItem(Identifier identifierOrTag)
		{
			if (ContainableItems != null && ContainableItems.Count != 0)
			{
				return ContainableItems.Any((RelatedItem c) => c.Identifiers.Contains(identifierOrTag) && !c.ExcludedIdentifiers.Contains(identifierOrTag));
			}
			return true;
		}
	}

	public readonly NamedEvent<ItemContainer> OnContainedItemsChanged = new NamedEvent<ItemContainer>();

	private bool alwaysContainedItemsSpawned;

	public readonly ItemInventory Inventory;

	private readonly List<ActiveContainedItem> activeContainedItems = new List<ActiveContainedItem>();

	private readonly List<ContainedItem> containedItems = new List<ContainedItem>();

	private List<ushort>[] itemIds;

	private int capacity;

	private int maxStackSize;

	private bool hideItems;

	private ImmutableHashSet<Identifier> autoInteractWithContainedTags = ImmutableHashSet<Identifier>.Empty;

	private readonly HashSet<Identifier> containableRestrictions = new HashSet<Identifier>();

	private float itemRotation;

	private readonly ImmutableArray<SlotRestrictions> slotRestrictions;

	private readonly List<ISerializableEntity> targets = new List<ISerializableEntity>();

	private float prevContainedItemRefreshRotation;

	private Vector2 prevContainedItemRefreshPosition;

	private float autoInjectCooldown = 1f;

	private const float AutoInjectInterval = 1f;

	private bool subContainersCanAutoInject;

	private ImmutableHashSet<Identifier> containableItemIdentifiers;

	public readonly bool HasSubContainers;

	public bool hasSignalConnections;

	private string totalConditionValueString = "";

	private string totalConditionPercentageString = "";

	private string totalItemsString = "";

	private float prevTotalConditionValue;

	private float prevTotalConditionPercentage;

	private int prevTotalItems;

	private bool initializingLoadedItems;

	[Serialize(5, IsPropertySaveable.No, "How many items can be contained inside this item.", "", false)]
	public int Capacity
	{
		get
		{
			return capacity;
		}
		private set
		{
			capacity = Math.Max(value, 0);
			MainContainerCapacity = value;
		}
	}

	public int MainContainerCapacity { get; private set; }

	[Serialize(64, IsPropertySaveable.No, "How many items can be stacked in one slot. Does not increase the maximum stack size of the items themselves, e.g. a stack of bullets could have a maximum size of 8 but the number of bullets in a specific weapon could be restricted to 6.", "", false)]
	public int MaxStackSize
	{
		get
		{
			return maxStackSize;
		}
		set
		{
			maxStackSize = Math.Max(value, 1);
		}
	}

	[Serialize(true, IsPropertySaveable.No, "Should the items contained inside this item be hidden. If set to false, you should use the ItemPos and ItemInterval properties to determine where the items get rendered.", "", false)]
	public bool HideItems
	{
		get
		{
			return hideItems;
		}
		set
		{
			hideItems = value;
			base.Drawable = !hideItems;
		}
	}

	[Serialize("0.0,0.0", IsPropertySaveable.No, "The position where the contained items get drawn at (offset from the upper left corner of the sprite in pixels).", "", false)]
	public Vector2 ItemPos { get; set; }

	[Serialize("0.0,0.0", IsPropertySaveable.No, "The interval at which the contained items are spaced apart from each other (in pixels).", "", false)]
	public Vector2 ItemInterval { get; set; }

	[Serialize(100, IsPropertySaveable.No, "How many items are placed in a row before starting a new row.", "", false)]
	public int ItemsPerRow { get; set; }

	[Serialize(false, IsPropertySaveable.No, "Should items be drawn based on their position within the inventory?", "", false)]
	public bool ItemsUseInventoryPlacement { get; set; }

	[Serialize(true, IsPropertySaveable.No, "Should the inventory of this item be visible when the item is selected. Note that this does not prevent dragging and dropping items to the item.", "", false)]
	public bool DrawInventory { get; set; }

	[Serialize(true, IsPropertySaveable.No, "Allow dragging and dropping items to deposit items into this inventory.", "", false)]
	public bool AllowDragAndDrop { get; set; }

	[Serialize(true, IsPropertySaveable.No, "", "", false)]
	public bool AllowSwappingContainedItems { get; set; }

	[Serialize(true, IsPropertySaveable.No, "Should a button that allows sorting the items alphabetically be shown in the container's UI panel?", "", false)]
	public bool ShowSortButton { get; set; }

	[Serialize(true, IsPropertySaveable.No, "Should a button that merges items into stacks be shown in the container's UI panel?", "", false)]
	public bool ShowMergeButton { get; set; }

	[Serialize(true, IsPropertySaveable.Yes, "When this item is equipped, and you 'quick use' (double click / equip button) another equippable item, should the game attempt to move that item inside this one?", "", false)]
	public bool QuickUseMovesItemsInside { get; set; }

	[Serialize(false, IsPropertySaveable.No, "If set to true, interacting with this item will make the character interact with the contained item(s), automatically picking them up if they can be picked up.", "", false)]
	public bool AutoInteractWithContained { get; set; }

	[Serialize("", IsPropertySaveable.Yes, "Interacting with this container will autointeract with contained items that have one of these tags. Only valid if AutoInteractWithContained is set to true.", "", false)]
	public string AutoInteractWithContainedTags
	{
		get
		{
			return autoInteractWithContainedTags.ConvertToString();
		}
		set
		{
			autoInteractWithContainedTags = value.ToIdentifiers().ToImmutableHashSet();
		}
	}

	[Serialize(true, IsPropertySaveable.No, "Is the container accessible in general.", "", false)]
	public bool AllowAccess { get; set; }

	[Serialize(false, IsPropertySaveable.No, "Is the container only accessible when it's broken. Doesn't apply to editors.", "", false)]
	public bool AccessOnlyWhenBroken { get; set; }

	[Serialize(true, IsPropertySaveable.No, "Is the container accessible when dropped.", "", false)]
	public bool AllowAccessWhenDropped { get; set; }

	[Serialize(5, IsPropertySaveable.No, "How many inventory slots the inventory has per row.", "", false)]
	public int SlotsPerRow { get; set; }

	[Editable]
	[Serialize("", IsPropertySaveable.Yes, "Define items (by identifiers or tags) that bots should place inside this container. If empty, no restrictions are applied.", "", false)]
	public string ContainableRestrictions
	{
		get
		{
			return string.Join(",", containableRestrictions);
		}
		set
		{
			containableRestrictions.Clear();
			if (value.IsNullOrEmpty())
			{
				return;
			}
			string[] array = value.Split(',');
			foreach (string s in array)
			{
				if (!s.IsNullOrWhiteSpace())
				{
					containableRestrictions.Add(s.ToIdentifier());
				}
			}
		}
	}

	[Editable]
	[Serialize(true, IsPropertySaveable.Yes, "Should this container be automatically filled with items?", "", false)]
	public bool AutoFill { get; set; }

	[Serialize(0f, IsPropertySaveable.No, "The rotation in which the contained sprites are drawn (in degrees).", "", false)]
	public float ItemRotation
	{
		get
		{
			return MathHelper.ToDegrees(itemRotation);
		}
		set
		{
			itemRotation = MathHelper.ToRadians(value);
		}
	}

	[Serialize("", IsPropertySaveable.No, "Specify an item for the container to spawn with.", "", false)]
	public string SpawnWithId { get; set; }

	[Serialize(false, IsPropertySaveable.No, "Should the items configured using SpawnWithId spawn if this item is broken.", "", false)]
	public bool SpawnWithIdWhenBroken { get; set; }

	[Serialize(false, IsPropertySaveable.No, "Should the items be injected into the user.", "", false)]
	public bool AutoInject { get; set; }

	[Serialize(0.5f, IsPropertySaveable.No, "The health threshold that the user must reach in order to activate the autoinjection.", "", false)]
	public float AutoInjectThreshold { get; set; }

	[Serialize(false, IsPropertySaveable.No, "", "", false)]
	public bool RemoveContainedItemsOnDeconstruct { get; set; }

	public bool Locked
	{
		get
		{
			return Inventory.Locked;
		}
		set
		{
			Inventory.Locked = value;
		}
	}

	public int ContainedItemCount => Inventory.AllItems.Count();

	public int ContainedNonBrokenItemCount => Inventory.AllItems.Count((Item it) => it.Condition > 0f);

	public int ExtraStackSize
	{
		get
		{
			return Inventory.ExtraStackSize;
		}
		set
		{
			Inventory.ExtraStackSize = value;
		}
	}

	public ImmutableHashSet<Identifier> ContainableItemIdentifiers => containableItemIdentifiers;

	public List<RelatedItem> ContainableItems { get; }

	public List<RelatedItem> AllSubContainableItems { get; }

	public bool ShouldBeContained(string[] identifiersOrTags, out bool isRestrictionsDefined)
	{
		isRestrictionsDefined = containableRestrictions.Any();
		if (slotRestrictions.None((SlotRestrictions s) => s.MatchesItem(item)))
		{
			return false;
		}
		if (!isRestrictionsDefined)
		{
			return true;
		}
		return identifiersOrTags.Any((string id) => containableRestrictions.Any((Identifier r) => r == id));
	}

	public bool ShouldBeContained(Item item, out bool isRestrictionsDefined)
	{
		isRestrictionsDefined = containableRestrictions.Any();
		if (slotRestrictions.None((SlotRestrictions s) => s.MatchesItem(item)))
		{
			return false;
		}
		if (!isRestrictionsDefined)
		{
			return true;
		}
		return containableRestrictions.Any((Identifier id) => item.Prefab.Identifier == id || item.HasTag(id));
	}

	public ItemContainer(Item item, ContentXElement element)
		: base(item, element)
	{
		int num = capacity;
		foreach (ContentXElement item2 in element.Elements())
		{
			string text = item2.Name.ToString().ToLowerInvariant();
			if (!(text == "containable"))
			{
				if (text == "subcontainer")
				{
					num += item2.GetAttributeInt("capacity", 1);
					HasSubContainers = true;
				}
				continue;
			}
			RelatedItem relatedItem = RelatedItem.Load(item2, returnEmpty: false, item.Name);
			if (relatedItem == null)
			{
				DebugConsole.ThrowError("Error in item config \"" + item.ConfigFilePath?.ToString() + "\" - containable with no identifiers.", null, element.ContentPackage);
				continue;
			}
			if (ContainableItems == null)
			{
				ContainableItems = new List<RelatedItem>();
			}
			ContainableItems.Add(relatedItem);
		}
		Inventory = new ItemInventory(item, this, num, SlotsPerRow);
		ExtraStackSize = element.GetAttributeInt("ExtraStackSize", 0);
		List<SlotRestrictions> list = new List<SlotRestrictions>(num);
		for (int i = 0; i < capacity; i++)
		{
			list.Add(new SlotRestrictions(maxStackSize, ContainableItems, autoInject: false));
		}
		int num2 = capacity;
		foreach (ContentXElement item3 in element.Elements())
		{
			if (item3.Name.ToString().ToLowerInvariant() != "subcontainer")
			{
				continue;
			}
			int attributeInt = item3.GetAttributeInt("capacity", 1);
			int attributeInt2 = item3.GetAttributeInt("maxstacksize", maxStackSize);
			bool attributeBool = item3.GetAttributeBool("autoinject", def: false);
			subContainersCanAutoInject |= attributeBool;
			List<RelatedItem> list2 = new List<RelatedItem>();
			foreach (ContentXElement item4 in item3.Elements())
			{
				if (item4.Name.ToString().ToLowerInvariant() != "containable")
				{
					continue;
				}
				RelatedItem relatedItem2 = RelatedItem.Load(item4, returnEmpty: false, item.Name);
				if (relatedItem2 == null)
				{
					DebugConsole.ThrowError("Error in item config \"" + item.ConfigFilePath?.ToString() + "\" - containable with no identifiers.", null, element.ContentPackage);
					continue;
				}
				list2.Add(relatedItem2);
				if (AllSubContainableItems == null)
				{
					AllSubContainableItems = new List<RelatedItem>();
				}
				AllSubContainableItems.Add(relatedItem2);
			}
			for (int j = num2; j < num2 + attributeInt; j++)
			{
				list.Add(new SlotRestrictions(attributeInt2, list2, attributeBool));
			}
			num2 += attributeInt;
		}
		capacity = num;
		slotRestrictions = list.ToImmutableArray();
	}

	public void ReloadContainableRestrictions(ContentXElement element)
	{
		int num = 0;
		foreach (ContentXElement childElement in element.GetChildElements("containable"))
		{
			RelatedItem relatedItem = RelatedItem.Load(childElement, returnEmpty: false, item.Name);
			if (relatedItem == null)
			{
				DebugConsole.ThrowError("Error when loading containable restrictions for \"" + item.Name + "\" - containable with no identifiers.", null, element.ContentPackage);
				continue;
			}
			ContainableItems[num] = relatedItem;
			num++;
			if (num < ContainableItems.Count)
			{
				continue;
			}
			break;
		}
		for (int i = 0; i < capacity; i++)
		{
			slotRestrictions[i].ContainableItems = ContainableItems;
		}
	}

	public int GetMaxStackSize(int slotIndex)
	{
		if (slotIndex < 0 || slotIndex >= capacity)
		{
			return 0;
		}
		return slotRestrictions[slotIndex].MaxStackSize;
	}

	public void OnItemContained(Item containedItem, bool triggerOnInsertedEffects = true)
	{
		int num = Inventory.FindIndex(containedItem);
		RelatedItem relatedItem = null;
		if (num >= 0 && num < slotRestrictions.Length && slotRestrictions[num].ContainableItems != null)
		{
			activeContainedItems.RemoveAll((ActiveContainedItem i) => i.Item == containedItem);
			foreach (RelatedItem containableItem in slotRestrictions[num].ContainableItems)
			{
				if (!containableItem.MatchesItem(containedItem))
				{
					continue;
				}
				if (relatedItem == null)
				{
					relatedItem = containableItem;
				}
				foreach (StatusEffect statusEffect in containableItem.StatusEffects)
				{
					ActiveContainedItem activeContainedItem = new ActiveContainedItem(containedItem, statusEffect, containableItem.ExcludeBroken, containableItem.ExcludeFullCondition, containableItem.BlameEquipperForDeath);
					activeContainedItems.Add(activeContainedItem);
					if (triggerOnInsertedEffects && ShouldApplyEffects(activeContainedItem))
					{
						Submarine submarine = item.Submarine;
						if ((submarine == null || !submarine.Loading) && !initializingLoadedItems && !containedItem.OnInsertedEffectsApplied)
						{
							activeContainedItem.StatusEffect.Apply(ActionType.OnInserted, 1f, item, targets);
						}
					}
				}
				if (triggerOnInsertedEffects)
				{
					containedItem.OnInsertedEffectsApplied = true;
				}
			}
		}
		ContainedItem containedItem2 = new ContainedItem(containedItem, relatedItem?.Hide ?? false, relatedItem?.ItemPos, relatedItem?.Rotation ?? 0f);
		containedItems.RemoveAll((ContainedItem d) => d.Item == containedItem);
		if (hideItems)
		{
			containedItems.Add(containedItem2);
		}
		else
		{
			int num2;
			for (num2 = 0; num2 < containedItems.Count && num > Inventory.FindIndex(containedItems[num2].Item); num2++)
			{
			}
			containedItems.Insert(num2, containedItem2);
		}
		if (item.GetComponent<Planter>() != null)
		{
			GameAnalyticsManager.AddDesignEvent("MicroInteraction:" + (GameMain.GameSession?.GameMode?.Preset.Identifier.Value ?? "null") + ":GardeningPlanted:" + containedItem.Prefab.Identifier);
		}
		IsActive = hasSignalConnections || activeContainedItems.Count > 0 || Inventory.AllItems.Any((Item it) => it.body != null);
		if (IsActive && item.GetRootInventoryOwner() is Character character && character.HasEquippedItem(item, null, (InvSlotType slot) => slot.HasFlag(InvSlotType.LeftHand) || slot.HasFlag(InvSlotType.RightHand)))
		{
			SetContainedActive(active: true);
		}
		if (containedItem.FlippedX != item.FlippedX)
		{
			containedItem.FlipX(relativeToSub: false);
		}
		if (containedItem.FlippedY != item.FlippedY)
		{
			containedItem.FlipY(relativeToSub: false);
		}
		item.SetContainedItemPositions();
		CharacterHUD.RecreateHudTextsIfFocused(item, containedItem);
		OnContainedItemsChanged.Invoke(this);
	}

	public override void Move(Vector2 amount, bool ignoreContacts = false)
	{
		SetContainedItemPositions();
	}

	public void OnItemRemoved(Item containedItem)
	{
		foreach (ActiveContainedItem activeContainedItem in activeContainedItems)
		{
			if (activeContainedItem.Item == containedItem && ShouldApplyEffects(activeContainedItem))
			{
				activeContainedItem.StatusEffect.Apply(ActionType.OnRemoved, 1f, item, targets);
			}
		}
		containedItem.OnInsertedEffectsApplied = false;
		activeContainedItems.RemoveAll((ActiveContainedItem i) => i.Item == containedItem);
		containedItems.RemoveAll((ContainedItem i) => i.Item == containedItem);
		item.SetContainedItemPositions();
		IsActive = hasSignalConnections || activeContainedItems.Count > 0 || Inventory.AllItems.Any((Item it) => it.body != null);
		CharacterHUD.RecreateHudTextsIfFocused(item, containedItem);
		OnContainedItemsChanged.Invoke(this);
	}

	public bool BlameEquipperForDeath()
	{
		return activeContainedItems.Any((ActiveContainedItem c) => c.BlameEquipperForDeath);
	}

	public bool CanBeContained(Item item)
	{
		if (!AllowAccessWhenDropped)
		{
			PhysicsBody body = base.item.body;
			if (body != null && body.Enabled)
			{
				return false;
			}
		}
		return slotRestrictions.Any((SlotRestrictions s) => s.MatchesItem(item));
	}

	public bool CanBeContained(Item item, int index)
	{
		if (index < 0 || index >= capacity)
		{
			return false;
		}
		if (!AllowAccessWhenDropped)
		{
			PhysicsBody body = base.item.body;
			if (body != null && body.Enabled)
			{
				return false;
			}
		}
		return slotRestrictions[index].MatchesItem(item);
	}

	public bool CanBeContained(ItemPrefab itemPrefab)
	{
		return slotRestrictions.Any((SlotRestrictions s) => s.MatchesItem(itemPrefab));
	}

	public bool CanBeContained(ItemPrefab itemPrefab, int index)
	{
		if (index < 0 || index >= capacity)
		{
			return false;
		}
		return slotRestrictions[index].MatchesItem(itemPrefab);
	}

	public bool ContainsItemsWithSameIdentifier(Item item)
	{
		if (item == null)
		{
			return false;
		}
		foreach (Item allItem in Inventory.AllItems)
		{
			if (allItem.Prefab.Identifier == item.Prefab.Identifier)
			{
				return true;
			}
		}
		return false;
	}

	public override void FlipX(bool relativeToSub)
	{
		base.FlipX(relativeToSub);
		if (HideItems || item.body == null)
		{
			return;
		}
		foreach (Item allItem in Inventory.AllItems)
		{
			if (allItem.body != null && allItem.body.Enabled && allItem.body.Dir != item.body.Dir)
			{
				allItem.FlipX(relativeToSub);
			}
		}
	}

	public override void Update(float deltaTime, Camera cam)
	{
		if (!string.IsNullOrEmpty(SpawnWithId) && !alwaysContainedItemsSpawned)
		{
			SpawnAlwaysContainedItems();
			alwaysContainedItemsSpawned = true;
		}
		if (hasSignalConnections)
		{
			float num = 0f;
			float num2 = 0f;
			int num3 = 0;
			foreach (Item allItem in Inventory.AllItems)
			{
				if (!MathUtils.NearlyEqual(allItem.Condition, 0f))
				{
					num += allItem.Condition;
					num2 += allItem.ConditionPercentage;
					num3++;
				}
			}
			if (!MathUtils.NearlyEqual(num, prevTotalConditionValue))
			{
				totalConditionValueString = ((int)num).ToString(CultureInfo.InvariantCulture);
				prevTotalConditionValue = num;
			}
			if (!MathUtils.NearlyEqual(num2, prevTotalConditionPercentage))
			{
				totalConditionPercentageString = ((int)num2).ToString(CultureInfo.InvariantCulture);
				prevTotalConditionPercentage = num2;
			}
			if (num3 != prevTotalItems)
			{
				totalItemsString = num3.ToString(CultureInfo.InvariantCulture);
				prevTotalItems = num3;
			}
			item.SendSignal(totalConditionValueString, "contained_conditions");
			item.SendSignal(totalConditionPercentageString, "contained_conditions_percentage");
			item.SendSignal(totalItemsString, "contained_items");
		}
		Character ownerCharacter;
		if (item.ParentInventory is CharacterInventory characterInventory)
		{
			SetContainedItemPositionsIfNeeded();
			if (AutoInject || subContainersCanAutoInject)
			{
				autoInjectCooldown -= deltaTime;
				if (autoInjectCooldown <= 0f)
				{
					Entity entity = characterInventory?.Owner;
					ownerCharacter = entity as Character;
					if (ownerCharacter != null && !ownerCharacter.IsDead && ownerCharacter.HealthPercentage / 100f <= AutoInjectThreshold && ownerCharacter.HasEquippedItem(item))
					{
						if (AutoInject)
						{
							Inventory.AllItemsMod.ForEach(delegate(Item i)
							{
								Inject(i);
							});
						}
						else
						{
							for (int num4 = 0; num4 < slotRestrictions.Length; num4++)
							{
								if (slotRestrictions[num4].AutoInject)
								{
									Inventory.GetItemsAt(num4).ForEachMod(delegate(Item i)
									{
										Inject(i);
									});
								}
							}
						}
						autoInjectCooldown = 1f;
					}
				}
			}
		}
		else if (item.body != null && item.body.Enabled)
		{
			if (item.body.FarseerBody.Awake)
			{
				SetContainedItemPositionsIfNeeded();
			}
		}
		else if (!hasSignalConnections && activeContainedItems.Count == 0)
		{
			IsActive = false;
			return;
		}
		foreach (ActiveContainedItem activeContainedItem in activeContainedItems)
		{
			if (ShouldApplyEffects(activeContainedItem))
			{
				StatusEffect statusEffect = activeContainedItem.StatusEffect;
				statusEffect.Apply(ActionType.OnActive, deltaTime, item, targets);
				statusEffect.Apply(ActionType.OnContaining, deltaTime, item, targets);
				Wearable component = item.GetComponent<Wearable>();
				if (component != null && component.IsActive)
				{
					statusEffect.Apply(ActionType.OnWearing, deltaTime, item, targets);
				}
			}
		}
		void Inject(Item item)
		{
			item.ApplyStatusEffects(ActionType.OnSuccess, 1f, ownerCharacter, null, ownerCharacter);
			item.ApplyStatusEffects(ActionType.OnUse, 1f, ownerCharacter, null, ownerCharacter);
			item.GetComponent<GeneticMaterial>()?.Equip(ownerCharacter);
		}
	}

	private bool ShouldApplyEffects(ActiveContainedItem activeContainedItem)
	{
		Item item = activeContainedItem.Item;
		if (activeContainedItem.ExcludeBroken && item.Condition <= 0f)
		{
			return false;
		}
		if (activeContainedItem.ExcludeFullCondition && item.IsFullCondition)
		{
			return false;
		}
		StatusEffect statusEffect = activeContainedItem.StatusEffect;
		targets.Clear();
		if (statusEffect.HasTargetType(StatusEffect.TargetType.This))
		{
			targets.AddRange(base.item.AllPropertyObjects);
		}
		if (statusEffect.HasTargetType(StatusEffect.TargetType.Contained))
		{
			targets.AddRange(item.AllPropertyObjects);
		}
		if (statusEffect.HasTargetType(StatusEffect.TargetType.Character) && base.item.ParentInventory?.Owner is Character character)
		{
			targets.Add(character);
		}
		if (statusEffect.HasTargetType(StatusEffect.TargetType.NearbyItems) || statusEffect.HasTargetType(StatusEffect.TargetType.NearbyCharacters))
		{
			statusEffect.AddNearbyTargets(base.item.WorldPosition, targets);
		}
		return true;
	}

	private void SetContainedItemPositionsIfNeeded()
	{
		if (Vector2.DistanceSquared(prevContainedItemRefreshPosition, item.Position) > 10f || Math.Abs((prevContainedItemRefreshRotation - item.body?.Rotation) ?? item.RotationRad) > 0.01f)
		{
			SetContainedItemPositions();
			prevContainedItemRefreshPosition = item.Position;
			prevContainedItemRefreshRotation = item.body?.Rotation ?? item.RotationRad;
		}
	}

	public override void UpdateBroken(float deltaTime, Camera cam)
	{
		if (IsActive)
		{
			Update(deltaTime, cam);
		}
	}

	public override bool HasRequiredItems(Character character, bool addMessage, LocalizedString msg = null)
	{
		if (IsAccessible())
		{
			return base.HasRequiredItems(character, addMessage, msg);
		}
		return false;
	}

	public bool IsAccessible()
	{
		if (!AllowAccess)
		{
			return false;
		}
		if (AccessOnlyWhenBroken)
		{
			Screen selected = Screen.Selected;
			if (selected != null && selected.IsEditor)
			{
				return true;
			}
			return item.Condition <= 0f;
		}
		return true;
	}

	public override bool Select(Character character)
	{
		if (item.Container != null)
		{
			return false;
		}
		if (!IsAccessible())
		{
			return false;
		}
		if (AutoInteractWithContained && character.SelectedItem == null)
		{
			Screen selected = Screen.Selected;
			if (selected == null || !selected.IsEditor)
			{
				foreach (Item allItem in Inventory.AllItems)
				{
					if (CanAutoInteractWithContained(allItem) && allItem.TryInteract(character))
					{
						character.FocusedItem = allItem;
						return false;
					}
				}
			}
		}
		AbilityItemContainer abilityObject = new AbilityItemContainer(item);
		character.CheckTalents(AbilityEffectType.OnOpenItemContainer, abilityObject);
		if (item.ParentInventory?.Owner == character)
		{
			return false;
		}
		return base.Select(character);
	}

	public override bool Pick(Character picker)
	{
		if (!IsAccessible())
		{
			return false;
		}
		if (AutoInteractWithContained)
		{
			Screen selected = Screen.Selected;
			if (selected == null || !selected.IsEditor)
			{
				foreach (Item allItem in Inventory.AllItems)
				{
					if (CanAutoInteractWithContained(allItem) && allItem.TryInteract(picker))
					{
						picker.FocusedItem = allItem;
						return true;
					}
				}
			}
		}
		IsActive = true;
		return picker != null;
	}

	public override bool Combine(Item item, Character user)
	{
		if (!AllowDragAndDrop && user != null)
		{
			return false;
		}
		if (!slotRestrictions.Any((SlotRestrictions s) => s.MatchesItem(item)))
		{
			return false;
		}
		if (user != null && !user.CanAccessInventory(Inventory))
		{
			return false;
		}
		if (base.Item.GetComponent<GeneticMaterial>() != null)
		{
			return false;
		}
		if (Inventory.TryPutItem(item, user))
		{
			IsActive = true;
			if (hideItems && item.body != null)
			{
				item.body.Enabled = false;
			}
			return true;
		}
		return false;
	}

	public override void Drop(Character dropper, bool setTransform = true)
	{
		IsActive = true;
		SetContainedActive(active: false);
	}

	public override void Equip(Character character)
	{
		IsActive = true;
		if (character != null && character.HasEquippedItem(item, null, (InvSlotType slot) => slot.HasFlag(InvSlotType.LeftHand) || slot.HasFlag(InvSlotType.RightHand)))
		{
			SetContainedActive(active: true);
		}
		else
		{
			SetContainedActive(active: false);
		}
	}

	private bool CanAutoInteractWithContained(Item containedItem)
	{
		if (AutoInteractWithContained)
		{
			if (!autoInteractWithContainedTags.None())
			{
				return autoInteractWithContainedTags.Any((Identifier t) => containedItem.HasTag(t));
			}
			return true;
		}
		return false;
	}

	private void SetContainedActive(bool active)
	{
		if ((ContainableItems == null || !ContainableItems.Any((RelatedItem c) => c.SetActive)) && (AllSubContainableItems == null || !AllSubContainableItems.Any((RelatedItem c) => c.SetActive)))
		{
			return;
		}
		foreach (Item allItem in Inventory.AllItems)
		{
			RelatedItem relatedItem = FindContainableItem(allItem);
			if (relatedItem == null || !relatedItem.SetActive)
			{
				continue;
			}
			foreach (ItemComponent component in allItem.Components)
			{
				component.IsActive = active;
			}
			if (allItem.body != null)
			{
				allItem.body.Enabled = active;
				if (active)
				{
					allItem.body.PhysEnabled = false;
				}
			}
		}
		if (active)
		{
			FlipX(relativeToSub: false);
		}
	}

	private RelatedItem FindContainableItem(Item item)
	{
		int num = Inventory.FindIndex(item);
		if (num == -1)
		{
			return null;
		}
		return slotRestrictions[num]?.ContainableItems?.FirstOrDefault((RelatedItem ci) => ci.MatchesItem(item));
	}

	public int? FindSuitableSubContainerIndex(Identifier itemTagOrIdentifier)
	{
		for (int i = 0; i < slotRestrictions.Length; i++)
		{
			if (slotRestrictions[i].MatchesItem(itemTagOrIdentifier))
			{
				return i;
			}
		}
		return null;
	}

	public override void ReceiveSignal(Signal signal, Connection connection)
	{
		switch (connection.Name)
		{
		case "activate":
		case "use":
		case "trigger_in":
			if (signal.value != "0")
			{
				item.Use(1f, signal.sender);
			}
			break;
		}
	}

	public void SetContainedItemPositions()
	{
		if (containedItems.Count == 0)
		{
			return;
		}
		PhysicsBody physicsBody = item.RootContainer?.body ?? item.body;
		Vector2 transformedItemIntervalHorizontal;
		Vector2 transformedItemIntervalVertical;
		bool flippedX;
		bool flippedY;
		Vector2 containedPosition = GetContainedPosition(drawPosition: false, out transformedItemIntervalHorizontal, out transformedItemIntervalVertical, out flippedX, out flippedY);
		int num = 0;
		Vector2 vector = containedPosition;
		foreach (ContainedItem containedItem in containedItems)
		{
			Vector2 vector2 = vector;
			if (containedItem.ItemPos.HasValue)
			{
				Vector2 value = containedItem.ItemPos.Value;
				if (item.body != null)
				{
					Matrix matrix = Matrix.CreateRotationZ(item.body.Rotation);
					value.X *= physicsBody.Dir;
					vector2 = Vector2.Transform(value, matrix) + item.body.Position;
				}
				else
				{
					vector2 = value;
					if (flippedX)
					{
						vector2.X = 0f - vector2.X;
						vector2.X += item.Rect.Width;
					}
					if (flippedY)
					{
						vector2.Y = 0f - vector2.Y;
						vector2.Y -= item.Rect.Height;
					}
					vector2 += new Vector2(item.Rect.X, item.Rect.Y);
					if (Math.Abs(item.RotationRad) > 0.01f)
					{
						Matrix matrix2 = Matrix.CreateRotationZ(item.RotationRad);
						vector2 = Vector2.Transform(vector2 - item.Position, matrix2) + item.Position;
					}
				}
			}
			if (containedItem.Item.body != null)
			{
				try
				{
					Vector2 position = ConvertUnits.ToSimUnits(vector2);
					float num2 = itemRotation;
					if (containedItem.Rotation != 0f)
					{
						num2 = MathHelper.ToRadians(containedItem.Rotation);
					}
					if (item.body != null)
					{
						num2 *= physicsBody.Dir;
						num2 += item.body.Rotation;
					}
					else
					{
						if (flippedX ^ flippedY)
						{
							num2 = 0f - num2;
						}
						num2 += 0f - item.RotationRad;
					}
					containedItem.Item.body.FarseerBody.SetTransformIgnoreContacts(ref position, num2);
					containedItem.Item.body.UpdateDrawPosition(interpolate: false);
				}
				catch (Exception ex)
				{
					DebugConsole.Log("SetTransformIgnoreContacts threw an exception in SetContainedItemPositions (" + ex.Message + ")\n" + ex.StackTrace.CleanupStackTrace());
					GameAnalyticsManager.AddErrorEventOnce("ItemContainer.SetContainedItemPositions.InvalidPosition:" + containedItem.Item.Name, GameAnalyticsManager.ErrorSeverity.Error, "SetTransformIgnoreContacts threw an exception in SetContainedItemPositions (" + ex.Message + ")\n" + ex.StackTrace.CleanupStackTrace());
				}
				containedItem.Item.body.Submarine = item.Submarine;
			}
			containedItem.Item.Rect = new Rectangle((int)(vector2.X - (float)containedItem.Item.Rect.Width / 2f), (int)(vector2.Y + (float)containedItem.Item.Rect.Height / 2f), containedItem.Item.Rect.Width, containedItem.Item.Rect.Height);
			containedItem.Item.Submarine = item.Submarine;
			containedItem.Item.CurrentHull = item.CurrentHull;
			containedItem.Item.SetContainedItemPositions();
			foreach (LightComponent component in containedItem.Item.GetComponents<LightComponent>())
			{
				component.SetLightSourceTransform();
			}
			num++;
			if (Math.Abs(ItemInterval.X) > 0.001f && Math.Abs(ItemInterval.Y) > 0.001f)
			{
				vector += transformedItemIntervalHorizontal;
				if (num % ItemsPerRow == 0)
				{
					vector = containedPosition;
					vector += transformedItemIntervalVertical * (num / ItemsPerRow);
				}
			}
			else
			{
				vector += transformedItemIntervalHorizontal + transformedItemIntervalVertical;
			}
		}
	}

	private Vector2 GetContainedPosition(bool drawPosition, out Vector2 transformedItemIntervalHorizontal, out Vector2 transformedItemIntervalVertical, out bool flippedX, out bool flippedY)
	{
		Vector2 vector = ItemPos * item.Scale;
		Vector2 vector2 = ItemInterval * item.Scale;
		transformedItemIntervalHorizontal = new Vector2(vector2.X, 0f);
		transformedItemIntervalVertical = new Vector2(0f, vector2.Y);
		if (item.RootContainer != null)
		{
			flippedX = item.RootContainer.FlippedX && item.RootContainer.Prefab.CanSpriteFlipX;
			flippedY = item.RootContainer.FlippedY && item.RootContainer.Prefab.CanSpriteFlipY;
		}
		else
		{
			flippedX = item.FlippedX && item.Prefab.CanSpriteFlipX;
			flippedY = item.FlippedY && item.Prefab.CanSpriteFlipY;
		}
		PhysicsBody physicsBody = item.RootContainer?.body ?? item.body;
		bool flag = physicsBody != null && physicsBody.Dir == -1f;
		if (ItemPos == Vector2.Zero && ItemInterval == Vector2.Zero && !drawPosition)
		{
			vector = item.Position;
		}
		else if (item.body == null)
		{
			if (flippedX)
			{
				vector.X = 0f - vector.X;
				vector.X += item.Rect.Width;
				vector2.X = 0f - vector2.X;
				transformedItemIntervalHorizontal.X = 0f - transformedItemIntervalHorizontal.X;
			}
			if (flippedY)
			{
				vector.Y = 0f - vector.Y;
				vector.Y -= item.Rect.Height;
				vector2.Y = 0f - vector2.Y;
				transformedItemIntervalVertical.Y = 0f - transformedItemIntervalVertical.Y;
			}
			vector += new Vector2(item.Rect.X, item.Rect.Y);
			if (drawPosition && item.Submarine != null)
			{
				vector += item.Submarine.DrawPosition;
			}
			if (Math.Abs(item.RotationRad) > 0.01f)
			{
				Matrix matrix = Matrix.CreateRotationZ(0f - item.RotationRad);
				vector = (drawPosition ? (Vector2.Transform(vector - item.DrawPosition, matrix) + item.DrawPosition) : (Vector2.Transform(vector - item.Position, matrix) + item.Position));
				transformedItemIntervalVertical = Vector2.Transform(transformedItemIntervalVertical, matrix);
				transformedItemIntervalHorizontal = Vector2.Transform(transformedItemIntervalHorizontal, matrix);
			}
		}
		else
		{
			Holdable component = item.GetComponent<Holdable>();
			if (component != null && component.Attachable)
			{
				vector -= item.Rect.Size.FlipY().ToVector2() / 2f;
			}
			Matrix matrix2 = Matrix.CreateRotationZ(drawPosition ? item.body.DrawRotation : item.body.Rotation);
			if (flag)
			{
				vector.X = 0f - vector.X;
				vector2.X = 0f - vector2.X;
				transformedItemIntervalHorizontal.X = 0f - transformedItemIntervalHorizontal.X;
			}
			vector = Vector2.Transform(vector, matrix2);
			transformedItemIntervalVertical = Vector2.Transform(transformedItemIntervalVertical, matrix2);
			transformedItemIntervalHorizontal = Vector2.Transform(transformedItemIntervalHorizontal, matrix2);
			vector += (drawPosition ? item.body.DrawPosition : item.body.Position);
		}
		return vector;
	}

	public override void OnItemLoaded()
	{
		Inventory.AllowSwappingContainedItems = AllowSwappingContainedItems;
		containableItemIdentifiers = slotRestrictions.SelectMany((SlotRestrictions s) => s.ContainableItems?.SelectMany((RelatedItem ri) => ri.Identifiers) ?? Enumerable.Empty<Identifier>()).ToImmutableHashSet();
		hasSignalConnections = item.Connections?.Any(delegate(Connection c)
		{
			switch (c.Name)
			{
			case "contained_conditions":
			case "contained_conditions_percentage":
			case "contained_items":
				return true;
			default:
				return false;
			}
		}) ?? false;
		if (item.Submarine == null || !item.Submarine.Loading)
		{
			SpawnAlwaysContainedItems();
		}
	}

	public override void OnMapLoaded()
	{
		if (itemIds != null)
		{
			initializingLoadedItems = true;
			for (ushort num = 0; num < itemIds.Length; num++)
			{
				if (num >= Inventory.Capacity)
				{
					Inventory.TryPutItem(base.item, null, null, createNetworkEvent: false);
				}
				else
				{
					foreach (ushort item2 in itemIds[num])
					{
						if (Entity.FindEntityByID(item2) is Item item)
						{
							Inventory.TryPutItem(item, num, allowSwapping: false, allowCombine: false, null, createNetworkEvent: false, ignoreCondition: true);
						}
					}
				}
			}
			initializingLoadedItems = false;
			itemIds = null;
		}
		if (base.item.Submarine?.Info != null && (base.item.Submarine.Info.IsOutpost || base.item.Submarine.Info.IsRuin))
		{
			if (SpawnWithId.Length > 0)
			{
				IsActive = true;
			}
		}
		else
		{
			SpawnAlwaysContainedItems();
		}
		SetContainedItemPositions();
	}

	private void SpawnAlwaysContainedItems()
	{
		if (SpawnWithId.Length <= 0 || (!(base.item.Condition > 0f) && !SpawnWithIdWhenBroken))
		{
			return;
		}
		string[] array = SpawnWithId.Split(',');
		string[] array2 = array;
		foreach (string id in array2)
		{
			ItemPrefab itemPrefab = ItemPrefab.Prefabs.Find((ItemPrefab m) => m.Identifier == id);
			if (itemPrefab == null || Inventory == null || !Inventory.CanProbablyBePut(itemPrefab))
			{
				continue;
			}
			if (0 == 0 && (Entity.Spawner == null || Entity.Spawner.Removed) && GameMain.NetworkMember == null)
			{
				Item item = new Item(itemPrefab, Vector2.Zero, null, 0);
				Inventory.TryPutItem(item, null, item.AllowedSlots, createNetworkEvent: false);
				alwaysContainedItemsSpawned = true;
			}
			else
			{
				IsActive = true;
				Entity.Spawner?.AddItemToSpawnQueue(itemPrefab, Inventory, null, null, delegate
				{
					alwaysContainedItemsSpawned = true;
				}, spawnIfInventoryFull: false);
			}
		}
	}

	protected override void ShallowRemoveComponentSpecific()
	{
	}

	protected override void RemoveComponentSpecific()
	{
		base.RemoveComponentSpecific();
		if (!Submarine.Unloading)
		{
			Inventory.AllItemsMod.ForEach(delegate(Item it)
			{
				it.Drop(null);
			});
		}
	}

	public override void Load(ContentXElement componentElement, bool usePrefabValues, IdRemap idRemap, bool isItemSwap)
	{
		base.Load(componentElement, usePrefabValues, idRemap, isItemSwap);
		string attributeString = componentElement.GetAttributeString("contained", "");
		string[] array = attributeString.Split(',');
		itemIds = new List<ushort>[array.Length];
		for (int i = 0; i < array.Length; i++)
		{
			List<ushort>[] array2 = itemIds;
			int num = i;
			if (array2[num] == null)
			{
				array2[num] = new List<ushort>();
			}
			string[] array3 = array[i].Split(';');
			foreach (string s in array3)
			{
				if (int.TryParse(s, out var result))
				{
					itemIds[i].Add(idRemap.GetOffsetId(result));
				}
			}
		}
		ExtraStackSize = componentElement.GetAttributeInt("ExtraStackSize", 0);
	}

	public override XElement Save(XElement parentElement)
	{
		XElement xElement = base.Save(parentElement);
		string[] array = new string[Inventory.Capacity];
		for (int i = 0; i < Inventory.Capacity; i++)
		{
			IEnumerable<Item> itemsAt = Inventory.GetItemsAt(i);
			array[i] = string.Join(';', itemsAt.Select((Item it) => it.ID.ToString()));
		}
		xElement.Add(new XAttribute("contained", string.Join(',', array)));
		xElement.Add(new XAttribute("ExtraStackSize", ExtraStackSize));
		return xElement;
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
