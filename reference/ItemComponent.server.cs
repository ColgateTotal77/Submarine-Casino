using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma.Extensions;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace Barotrauma.Items.Components;

internal class ItemComponent : ISerializableEntity
{
	public readonly record struct ItemUseInfo(Item Item, Character User);

	public interface IEventData
	{
	}

	protected Item item;

	protected string name;

	private bool isActive;

	protected bool characterUsable;

	protected bool canBePicked;

	protected bool canBeSelected;

	protected bool canBeCombined;

	protected bool removeOnCombined;

	public bool WasUsed;

	public bool WasSecondaryUsed;

	public readonly Dictionary<ActionType, List<StatusEffect>> statusEffectLists;

	public Dictionary<RelatedItem.RelationType, List<RelatedItem>> RequiredItems;

	public readonly List<RelatedItem> DisabledRequiredItems = new List<RelatedItem>();

	public readonly List<Skill> RequiredSkills = new List<Skill>();

	private ItemComponent parent;

	public readonly ContentXElement originalElement;

	protected const float CorrectionDelay = 1f;

	protected CoroutineHandle delayedCorrectionCoroutine;

	public Action<bool> OnActiveStateChanged;

	private bool drawable = true;

	public List<PropertyConditional> IsActiveConditionals;

	public readonly NamedEvent<ItemUseInfo> OnUsed = new NamedEvent<ItemUseInfo>();

	public readonly bool InheritStatusEffects;

	protected const float AIUpdateInterval = 0.2f;

	protected float aiUpdateTimer;

	public ItemComponent Parent
	{
		get
		{
			return parent;
		}
		set
		{
			if (parent == value)
			{
				return;
			}
			if (InheritParentIsActive)
			{
				if (parent != null)
				{
					ItemComponent itemComponent = parent;
					itemComponent.OnActiveStateChanged = (Action<bool>)Delegate.Remove(itemComponent.OnActiveStateChanged, new Action<bool>(SetActiveState));
				}
				if (value != null)
				{
					value.OnActiveStateChanged = (Action<bool>)Delegate.Combine(value.OnActiveStateChanged, new Action<bool>(SetActiveState));
				}
			}
			parent = value;
		}
	}

	[Serialize(true, IsPropertySaveable.No, "If this is a child component of another component, should this component inherit the IsActive state of the parent?", "", false)]
	public bool InheritParentIsActive { get; set; }

	public virtual bool DontTransferInventoryBetweenSubs => false;

	public virtual bool DisallowSellingItemsFromContainer => false;

	[Editable]
	[Serialize(0f, IsPropertySaveable.No, "How long it takes to pick up the item (in seconds).", "", false)]
	public float PickingTime { get; set; }

	[Serialize("", IsPropertySaveable.No, "What to display on the progress bar when this item is being picked.", "", false)]
	public string PickingMsg { get; set; }

	public Dictionary<Identifier, SerializableProperty> SerializableProperties { get; protected set; }

	public virtual bool IsActive
	{
		get
		{
			return isActive;
		}
		set
		{
			if (value != IsActive)
			{
				OnActiveStateChanged?.Invoke(value);
			}
			isActive = value;
		}
	}

	[Serialize(PropertyConditional.LogicalOperatorType.And, IsPropertySaveable.No, "", "", false)]
	public PropertyConditional.LogicalOperatorType IsActiveConditionalComparison { get; set; }

	public bool Drawable
	{
		get
		{
			return drawable;
		}
		set
		{
			if (value == drawable)
			{
				return;
			}
			if (!(this is IDrawableComponent))
			{
				DebugConsole.ThrowError("Couldn't make \"" + this?.ToString() + "\" drawable (the component doesn't implement the IDrawableComponent interface)");
				return;
			}
			drawable = value;
			if (drawable)
			{
				item.EnableDrawableComponent((IDrawableComponent)this);
			}
			else
			{
				item.DisableDrawableComponent((IDrawableComponent)this);
			}
		}
	}

	[Editable]
	[Serialize(false, IsPropertySaveable.No, "Can the item be picked up (or interacted with, if the pick action does something else than picking up the item).", "", false)]
	public bool CanBePicked
	{
		get
		{
			return canBePicked;
		}
		set
		{
			canBePicked = value;
		}
	}

	[Serialize(false, IsPropertySaveable.No, "Should the interface of the item (if it has one) be drawn when the item is equipped.", "", false)]
	public bool DrawHudWhenEquipped { get; protected set; }

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.OnlyByStatusEffectsAndNetwork, false)]
	public bool LockGuiFramePosition { get; set; }

	[Serialize("0,0", IsPropertySaveable.Yes, "", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.OnlyByStatusEffectsAndNetwork, false)]
	public Point GuiFrameOffset { get; set; }

	[Serialize(false, IsPropertySaveable.No, "Can the item be selected by interacting with it.", "", false)]
	public bool CanBeSelected
	{
		get
		{
			return canBeSelected;
		}
		set
		{
			canBeSelected = value;
		}
	}

	[Serialize(false, IsPropertySaveable.No, "Can the item be combined with other items of the same type.", "", false)]
	public bool CanBeCombined
	{
		get
		{
			return canBeCombined;
		}
		set
		{
			canBeCombined = value;
		}
	}

	[Serialize(false, IsPropertySaveable.No, "Should the item be removed if combining it with an other item causes the condition of this item to drop to 0.", "", false)]
	public bool RemoveOnCombined
	{
		get
		{
			return removeOnCombined;
		}
		set
		{
			removeOnCombined = value;
		}
	}

	[Serialize(false, IsPropertySaveable.No, "Can the \"Use\" action of the item be triggered by characters or just other items/StatusEffects.", "", false)]
	public bool CharacterUsable
	{
		get
		{
			return characterUsable;
		}
		set
		{
			characterUsable = value;
		}
	}

	[Serialize(true, IsPropertySaveable.No, "Can the properties of the component be edited in-game (only applicable if the component has in-game editable properties).", "", false)]
	[Editable]
	public bool AllowInGameEditing { get; set; }

	public InputType PickKey { get; protected set; }

	public InputType SelectKey { get; protected set; }

	[Serialize(false, IsPropertySaveable.No, "Should the item be deleted when it's used.", "", false)]
	public bool DeleteOnUse { get; set; }

	public Item Item => item;

	public string Name => name;

	[Editable]
	[Serialize("", IsPropertySaveable.Yes, "A text displayed next to the item when it's highlighted (generally instructs how to interact with the item, e.g. \"[Mouse1] Pick up\").", "ItemMsg", false)]
	public string Msg { get; set; }

	public LocalizedString DisplayMsg { get; set; }

	[Serialize(0f, IsPropertySaveable.No, "How useful the item is in combat? Used by AI to decide which item it should use as a weapon. For the sake of clarity, use a value between 0 and 100 (not forced). Note that there's also a generic BotPriority for all item prefabs.", "", false)]
	public float CombatPriority { get; private set; }

	[Serialize(0, IsPropertySaveable.Yes, "", "", true)]
	public int ManuallySelectedSound { get; private set; }

	public float Speed => item.Speed;

	public virtual bool UpdateWhenInactive => false;

	[Serialize(false, IsPropertySaveable.No, "If true, the component will retain its normal functionality when the item reaches 0 condition.", "", false)]
	public bool UpdateWhenBroken { get; set; }

	private bool LoadElemProjSpecific(ContentXElement subElement)
	{
		string text = subElement.Name.ToString().ToLowerInvariant();
		if (!(text == "guiframe") && !(text == "sound"))
		{
			return false;
		}
		return true;
	}

	public virtual IEventData ServerGetEventData()
	{
		return null;
	}

	public ItemComponent(Item item, ContentXElement element)
	{
		Item item2 = item;
		base..ctor();
		ItemComponent itemComponent = this;
		this.item = item2;
		originalElement = element;
		name = element.Name.ToString();
		SerializableProperties = SerializableProperty.GetProperties(this);
		RequiredItems = new Dictionary<RelatedItem.RelationType, List<RelatedItem>>();
		SelectKey = InputType.Select;
		try
		{
			string attributeString = element.GetAttributeString("selectkey", "Select");
			attributeString = ToolBox.ConvertInputType(attributeString);
			SelectKey = (InputType)Enum.Parse(typeof(InputType), attributeString, ignoreCase: true);
		}
		catch (Exception e)
		{
			DebugConsole.ThrowError("Invalid select key in " + element?.ToString() + "!", e, element.ContentPackage);
		}
		PickKey = InputType.Select;
		try
		{
			string attributeString2 = element.GetAttributeString("pickkey", "Select");
			attributeString2 = ToolBox.ConvertInputType(attributeString2);
			PickKey = (InputType)Enum.Parse(typeof(InputType), attributeString2, ignoreCase: true);
		}
		catch (Exception e2)
		{
			DebugConsole.ThrowError("Invalid pick key in " + element?.ToString() + "!", e2, element.ContentPackage);
		}
		SerializableProperties = SerializableProperty.DeserializeProperties(this, element);
		ParseMsg();
		string inheritRequiredSkillsFrom = element.GetAttributeString("inheritrequiredskillsfrom", "");
		if (!string.IsNullOrEmpty(inheritRequiredSkillsFrom))
		{
			ItemComponent itemComponent2 = item2.Components.Find((ItemComponent ic) => ic.Name.Equals(inheritRequiredSkillsFrom, StringComparison.OrdinalIgnoreCase));
			if (itemComponent2 == null)
			{
				DebugConsole.ThrowError($"Error in item \"{item2.Name}\" - component \"{name}\" is set to inherit its required skills from \"{inheritRequiredSkillsFrom}\", but a component of that type couldn't be found.", null, element.ContentPackage);
			}
			else
			{
				RequiredSkills = itemComponent2.RequiredSkills;
			}
		}
		string inheritStatusEffectsFrom = element.GetAttributeString("inheritstatuseffectsfrom", "");
		if (!string.IsNullOrEmpty(inheritStatusEffectsFrom))
		{
			InheritStatusEffects = true;
			ItemComponent itemComponent3 = item2.Components.Find((ItemComponent ic) => ic.Name.Equals(inheritStatusEffectsFrom, StringComparison.OrdinalIgnoreCase));
			if (itemComponent3 == null)
			{
				DebugConsole.ThrowError($"Error in item \"{item2.Name}\" - component \"{name}\" is set to inherit its StatusEffects from \"{inheritStatusEffectsFrom}\", but a component of that type couldn't be found.", null, element.ContentPackage);
			}
			else if (itemComponent3.statusEffectLists != null)
			{
				if (statusEffectLists == null)
				{
					statusEffectLists = new Dictionary<ActionType, List<StatusEffect>>();
				}
				foreach (KeyValuePair<ActionType, List<StatusEffect>> statusEffectList in itemComponent3.statusEffectLists)
				{
					if (!statusEffectLists.TryGetValue(statusEffectList.Key, out var value))
					{
						value = new List<StatusEffect>();
						statusEffectLists.Add(statusEffectList.Key, value);
					}
					value.AddRange(statusEffectList.Value);
				}
			}
		}
		foreach (ContentXElement item3 in element.Elements())
		{
			switch (item3.Name.ToString().ToLowerInvariant())
			{
			case "activeconditional":
			case "isactiveconditional":
			case "isactive":
				if (IsActiveConditionals == null)
				{
					IsActiveConditionals = new List<PropertyConditional>();
				}
				IsActiveConditionals.AddRange(PropertyConditional.FromXElement(item3));
				continue;
			case "requireditem":
			case "requireditems":
				SetRequiredItems(item3, allowEmpty: true);
				continue;
			case "requiredskill":
			case "requiredskills":
				if (item3.GetAttribute("name") != null)
				{
					DebugConsole.ThrowError("Error in item config \"" + item2.ConfigFilePath?.ToString() + "\" - skill requirement in component " + GetType().ToString() + " should use a skill identifier instead of the name of the skill.", null, element.ContentPackage);
				}
				else
				{
					Identifier attributeIdentifier = item3.GetAttributeIdentifier("identifier", "");
					RequiredSkills.Add(new Skill(attributeIdentifier, item3.GetAttributeInt("level", 0)));
				}
				continue;
			case "statuseffect":
				if (statusEffectLists == null)
				{
					statusEffectLists = new Dictionary<ActionType, List<StatusEffect>>();
				}
				LoadStatusEffect(item3);
				continue;
			}
			if (LoadElemProjSpecific(item3))
			{
				continue;
			}
			ItemComponent itemComponent4 = Load(item3, item2, errorMessages: false);
			if (itemComponent4 != null)
			{
				itemComponent4.Parent = this;
				if (itemComponent4.InheritParentIsActive)
				{
					itemComponent4.IsActive = isActive;
					OnActiveStateChanged = (Action<bool>)Delegate.Combine(OnActiveStateChanged, new Action<bool>(itemComponent4.SetActiveState));
				}
				item2.AddComponent(itemComponent4);
			}
		}
		void LoadStatusEffect(ContentXElement subElement)
		{
			StatusEffect statusEffect = StatusEffect.Load(subElement, item2.Name + ", " + GetType().Name);
			if (!statusEffectLists.TryGetValue(statusEffect.type, out var value2))
			{
				value2 = new List<StatusEffect>();
				statusEffectLists.Add(statusEffect.type, value2);
			}
			value2.Add(statusEffect);
		}
	}

	private void SetActiveState(bool isActive)
	{
		IsActive = isActive;
	}

	public void SetRequiredItems(ContentXElement element, bool allowEmpty = false)
	{
		bool returnEmpty = false;
		RelatedItem relatedItem = RelatedItem.Load(element, returnEmpty, item.Name);
		if (relatedItem != null)
		{
			if (relatedItem.Identifiers.Count == 0)
			{
				DisabledRequiredItems.Add(relatedItem);
				return;
			}
			if (!RequiredItems.ContainsKey(relatedItem.Type))
			{
				RequiredItems.Add(relatedItem.Type, new List<RelatedItem>());
			}
			RequiredItems[relatedItem.Type].Add(relatedItem);
		}
		else if (!allowEmpty)
		{
			DebugConsole.ThrowError("Error in item config \"" + item.ConfigFilePath?.ToString() + "\" - component " + GetType().ToString() + " requires an item with no identifiers.", null, element.ContentPackage);
		}
	}

	public virtual void Move(Vector2 amount, bool ignoreContacts = false)
	{
	}

	public virtual bool Pick(Character picker)
	{
		return false;
	}

	public virtual bool Select(Character character)
	{
		return CanBeSelected;
	}

	public virtual void Drop(Character dropper, bool setTransform = true)
	{
	}

	public virtual bool CrewAIOperate(float deltaTime, Character character, AIObjectiveOperateItem objective)
	{
		return false;
	}

	public virtual void Update(float deltaTime, Camera cam)
	{
		ApplyStatusEffects(ActionType.OnActive, deltaTime);
	}

	public virtual void UpdateBroken(float deltaTime, Camera cam)
	{
	}

	public virtual bool Use(float deltaTime, Character character = null)
	{
		if (!characterUsable)
		{
			return character == null;
		}
		return true;
	}

	public virtual bool SecondaryUse(float deltaTime, Character character = null)
	{
		return false;
	}

	public virtual void Equip(Character character)
	{
	}

	public virtual void Unequip(Character character)
	{
	}

	public virtual void ReceiveSignal(Signal signal, Connection connection)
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
		case "toggle":
			if (signal.value != "0")
			{
				IsActive = !isActive;
			}
			break;
		case "set_active":
		case "set_state":
			IsActive = signal.value != "0";
			break;
		}
	}

	public virtual bool Combine(Item item, Character user)
	{
		if (canBeCombined && this.item.Prefab == item.Prefab && item.Condition > 0f && this.item.Condition > 0f && !item.IsFullCondition && !this.item.IsFullCondition)
		{
			float num = Math.Min(item.Condition, this.item.MaxCondition - this.item.Condition);
			if (MathUtils.NearlyEqual(num, 0f))
			{
				return false;
			}
			if (removeOnCombined)
			{
				if (item.Condition - num <= 0f)
				{
					if (item.ParentInventory != null)
					{
						if (item.ParentInventory.Owner is Character character && character.HeldItems.Contains(item))
						{
							item.Unequip(character);
						}
						item.ParentInventory.RemoveItem(item);
					}
					RemoveItem(item);
				}
				else
				{
					item.Condition -= num;
				}
				if (Item.Condition + num <= 0f)
				{
					if (Item.ParentInventory != null)
					{
						if (Item.ParentInventory.Owner is Character character2 && character2.HeldItems.Contains(Item))
						{
							Item.Unequip(character2);
						}
						Item.ParentInventory.RemoveItem(Item);
					}
					RemoveItem(Item);
				}
				else
				{
					Item.Condition += num;
				}
			}
			else
			{
				Item.Condition += num;
				item.Condition -= num;
			}
			return true;
		}
		return false;
		static void RemoveItem(Item item2)
		{
			Screen selected = Screen.Selected;
			if (selected != null && selected.IsEditor)
			{
				item2?.Remove();
			}
			else
			{
				Entity.Spawner?.AddItemToRemoveQueue(item2);
			}
		}
	}

	public void Remove()
	{
		if (delayedCorrectionCoroutine != null)
		{
			CoroutineManager.StopCoroutines(delayedCorrectionCoroutine);
			delayedCorrectionCoroutine = null;
		}
		RemoveComponentSpecific();
	}

	public void ShallowRemove()
	{
		ShallowRemoveComponentSpecific();
	}

	protected virtual void ShallowRemoveComponentSpecific()
	{
		RemoveComponentSpecific();
	}

	protected virtual void RemoveComponentSpecific()
	{
	}

	protected string GetTextureDirectory(ContentXElement subElement)
	{
		return item.Prefab.GetTexturePath(subElement, item.Prefab.ParentPrefab);
	}

	public bool HasRequiredSkills(Character character)
	{
		Skill insufficientSkill;
		return HasRequiredSkills(character, out insufficientSkill);
	}

	public bool HasRequiredSkills(Character character, out Skill insufficientSkill)
	{
		foreach (Skill requiredSkill in RequiredSkills)
		{
			float skillLevel = character.GetSkillLevel(requiredSkill.Identifier);
			if (skillLevel < requiredSkill.Level * GetSkillMultiplier())
			{
				insufficientSkill = requiredSkill;
				return false;
			}
		}
		insufficientSkill = null;
		return true;
	}

	public virtual float GetSkillMultiplier()
	{
		return 1f;
	}

	public float DegreeOfSuccess(Character character)
	{
		return DegreeOfSuccess(character, RequiredSkills);
	}

	public float DegreeOfSuccess(Character character, List<Skill> requiredSkills)
	{
		if (requiredSkills.Count == 0)
		{
			return 1f;
		}
		if (character == null)
		{
			string text = "ItemComponent.DegreeOfSuccess failed (character was null).\n" + Environment.StackTrace.CleanupStackTrace();
			DebugConsole.ThrowError(text);
			GameAnalyticsManager.AddErrorEventOnce("ItemComponent.DegreeOfSuccess:CharacterNull", GameAnalyticsManager.ErrorSeverity.Error, text);
			return 0f;
		}
		float num = 0f;
		for (int i = 0; i < requiredSkills.Count; i++)
		{
			float skillLevel = character.GetSkillLevel(requiredSkills[i].Identifier);
			num += skillLevel - requiredSkills[i].Level;
		}
		float num2 = num / (float)requiredSkills.Count;
		return (num2 + 100f) / 2f / 100f;
	}

	public virtual void FlipX(bool relativeToSub)
	{
	}

	public virtual void FlipY(bool relativeToSub)
	{
	}

	public bool IsEmpty(Character user)
	{
		if (HasRequiredContainedItems(user, addMessage: false))
		{
			if (Item.OwnInventory != null)
			{
				return !Item.OwnInventory.AllItems.Any((Item i) => i.Condition > 0f);
			}
			return false;
		}
		return true;
	}

	public bool HasRequiredContainedItems(Character user, bool addMessage, LocalizedString msg = null)
	{
		if (!RequiredItems.ContainsKey(RelatedItem.RelationType.Contained))
		{
			return true;
		}
		if (item.OwnInventory == null)
		{
			return false;
		}
		foreach (RelatedItem item in RequiredItems[RelatedItem.RelationType.Contained])
		{
			if (!item.CheckRequirements(user, this.item))
			{
				return false;
			}
		}
		return true;
	}

	public virtual bool HasAccess(Character character)
	{
		if (character.IsBot && item.IgnoreByAI(character))
		{
			return false;
		}
		if (!item.IsInteractable(character))
		{
			return false;
		}
		if (RequiredItems.Count == 0)
		{
			return true;
		}
		if (character.Inventory != null && RequiredItems.TryGetValue(RelatedItem.RelationType.Picked, out var value))
		{
			foreach (RelatedItem item in value)
			{
				foreach (Item allItem in character.Inventory.AllItems)
				{
					if (item.MatchesItem(allItem))
					{
						IdCard component = allItem.GetComponent<IdCard>();
						if (component == null || CheckIdCardAccess(item, component))
						{
							return true;
						}
					}
				}
			}
		}
		return false;
	}

	private bool CheckIdCardAccess(RelatedItem relatedItem, IdCard idCard)
	{
		Submarine submarine = item.Submarine;
		if (submarine != null && !submarine.IsRespawnShuttle)
		{
			if (idCard.TeamID != CharacterTeamType.None && idCard.TeamID != item.Submarine.TeamID && relatedItem.Identifiers.Any((Identifier id) => id != "idcard"))
			{
				if (!(GameMain.GameSession?.GameMode is PvPMode))
				{
					return false;
				}
				if (item.Submarine.TeamID != CharacterTeamType.FriendlyNPC && item.Submarine.TeamID != CharacterTeamType.None)
				{
					return false;
				}
			}
			else if (idCard.SubmarineSpecificID != 0 && item.Submarine.SubmarineSpecificIDTag != idCard.SubmarineSpecificID)
			{
				return false;
			}
		}
		return true;
	}

	public virtual bool HasRequiredItems(Character character, bool addMessage, LocalizedString msg = null)
	{
		if (RequiredItems.None())
		{
			return true;
		}
		if (character.Inventory == null)
		{
			return false;
		}
		bool hasRequiredItems = false;
		bool flag = true;
		if (RequiredItems.ContainsKey(RelatedItem.RelationType.Equipped))
		{
			foreach (RelatedItem item in RequiredItems[RelatedItem.RelationType.Equipped])
			{
				flag = CheckItems(item, character.HeldItems);
				if (!flag)
				{
					break;
				}
			}
		}
		if (flag && RequiredItems.ContainsKey(RelatedItem.RelationType.Picked))
		{
			foreach (RelatedItem item2 in RequiredItems[RelatedItem.RelationType.Picked])
			{
				if (!CheckItems(item2, character.Inventory.AllItems))
				{
					break;
				}
			}
		}
		return hasRequiredItems;
		bool CheckItems(RelatedItem relatedItem, IEnumerable<Item> itemList)
		{
			bool flag2 = false;
			bool flag3 = false;
			if (relatedItem.IgnoreInEditor && flag3)
			{
				hasRequiredItems = true;
			}
			else if (relatedItem.IsOptional)
			{
				if (!hasRequiredItems)
				{
					hasRequiredItems = itemList.Any(Predicate);
				}
			}
			else
			{
				if (itemList.Any(Predicate))
				{
					hasRequiredItems = !relatedItem.RequireEmpty;
				}
				else
				{
					hasRequiredItems = relatedItem.MatchOnEmpty || relatedItem.RequireEmpty;
				}
				if (!hasRequiredItems)
				{
					flag2 = true;
				}
			}
			if (!hasRequiredItems && msg == null && !relatedItem.Msg.IsNullOrEmpty())
			{
				msg = relatedItem.Msg;
			}
			return !flag2;
			bool Predicate(Item it)
			{
				if (it == null || it.Condition <= 0f || !relatedItem.MatchesItem(it))
				{
					return false;
				}
				IdCard component = it.GetComponent<IdCard>();
				if (component != null && !CheckIdCardAccess(relatedItem, component))
				{
					return false;
				}
				return true;
			}
		}
	}

	public void ApplyStatusEffects(ActionType type, float deltaTime, Character character = null, Limb targetLimb = null, Entity useTarget = null, Character user = null, Vector2? worldPosition = null, float attackMultiplier = 1f)
	{
		if (statusEffectLists == null || !statusEffectLists.TryGetValue(type, out var value))
		{
			return;
		}
		bool flag = item.Condition <= 0f;
		bool flag2 = false;
		foreach (StatusEffect item in value)
		{
			if (!flag || item.AllowWhenBroken || item.type == ActionType.OnBroken)
			{
				if (user != null)
				{
					item.SetUser(user);
				}
				item.AttackMultiplier = attackMultiplier;
				Character character2 = character;
				if (user != null && item.HasTargetType(StatusEffect.TargetType.Character) && !item.HasTargetType(StatusEffect.TargetType.UseTarget))
				{
					character2 = user;
				}
				this.item.ApplyStatusEffect(item, type, deltaTime, character2, targetLimb, useTarget, isNetworkEvent: false, checkCondition: false, worldPosition);
				item.AttackMultiplier = 1f;
				flag2 |= item.ReducesItemCondition();
			}
		}
		if (!flag2 || user == null || type == ActionType.OnBroken)
		{
			return;
		}
		foreach (ItemComponent component in this.item.Components)
		{
			if (component.statusEffectLists == null || !component.statusEffectLists.TryGetValue(ActionType.OnBroken, out var value2))
			{
				continue;
			}
			foreach (StatusEffect item2 in value2)
			{
				item2.SetUser(user);
			}
		}
	}

	public virtual void Load(ContentXElement componentElement, bool usePrefabValues, IdRemap idRemap, bool isItemSwap)
	{
		if (componentElement != (ContentXElement)null)
		{
			foreach (XAttribute item in componentElement.Attributes())
			{
				if (!SerializableProperties.TryGetValue(item.NameAsIdentifier(), out var value))
				{
					continue;
				}
				if (!value.OverridePrefabValues && usePrefabValues)
				{
					if (!isItemSwap)
					{
						continue;
					}
					Editable attribute = value.GetAttribute<Editable>();
					if (attribute == null || !attribute.TransferToSwappedItem)
					{
						continue;
					}
				}
				value.TrySetValue(this, item.Value);
			}
			ParseMsg();
			OverrideRequiredItems(componentElement);
		}
		if (this.item.Submarine != null)
		{
			SerializableProperty.UpgradeGameVersion(this, originalElement, this.item.Submarine.Info.GameVersion);
		}
	}

	public virtual void OnMapLoaded()
	{
	}

	public virtual void OnItemLoaded()
	{
	}

	public virtual void Clone(ItemComponent original)
	{
	}

	public virtual void OnScaleChanged()
	{
	}

	public virtual void OnInventoryChanged()
	{
	}

	public static ItemComponent Load(ContentXElement element, Item item, bool errorMessages = true)
	{
		Identifier typeName = element.NameAsIdentifier();
		Type type;
		try
		{
			type = ReflectionUtils.GetDerivedNonAbstract<ItemComponent>().Append<Type>(typeof(ItemComponent)).FirstOrDefault((Type t) => t.Name == typeName);
			if (type == null)
			{
				if (errorMessages)
				{
					DebugConsole.ThrowError($"Could not find the component \"{typeName}\" ({item.Prefab.ContentFile.Path})", null, element.ContentPackage);
				}
				return null;
			}
		}
		catch (Exception e)
		{
			if (errorMessages)
			{
				DebugConsole.ThrowError($"Could not find the component \"{typeName}\" ({item.Prefab.ContentFile.Path})", e, element.ContentPackage);
			}
			return null;
		}
		ConstructorInfo constructor;
		try
		{
			if (type != typeof(ItemComponent) && !type.IsSubclassOf(typeof(ItemComponent)))
			{
				return null;
			}
			constructor = type.GetConstructor(new Type[2]
			{
				typeof(Item),
				typeof(ContentXElement)
			});
			if (constructor == null)
			{
				DebugConsole.ThrowError($"Could not find the constructor of the component \"{typeName}\" ({item.Prefab.ContentFile.Path})", null, element.ContentPackage);
				return null;
			}
		}
		catch (Exception e2)
		{
			DebugConsole.ThrowError($"Could not find the constructor of the component \"{typeName}\" ({item.Prefab.ContentFile.Path})", e2, element.ContentPackage);
			return null;
		}
		ItemComponent itemComponent = null;
		try
		{
			object[] parameters = new object[2] { item, element };
			object obj = constructor.Invoke(parameters);
			itemComponent = (ItemComponent)obj;
			itemComponent.name = element.Name.ToString();
		}
		catch (TargetInvocationException ex)
		{
			DebugConsole.ThrowError($"Error while loading component of the type {type}.", ex.InnerException, element.ContentPackage);
			GameAnalyticsManager.AddErrorEventOnce($"ItemComponent.Load:TargetInvocationException{item.Name}{element.Name}", GameAnalyticsManager.ErrorSeverity.Error, $"Error while loading entity of the type {type} ({ex.InnerException})\n{Environment.StackTrace.CleanupStackTrace()}");
		}
		return itemComponent;
	}

	public virtual XElement Save(XElement parentElement)
	{
		XElement xElement = new XElement(name);
		foreach (KeyValuePair<RelatedItem.RelationType, List<RelatedItem>> requiredItem in RequiredItems)
		{
			foreach (RelatedItem item in requiredItem.Value)
			{
				XElement xElement2 = new XElement("requireditem");
				item.Save(xElement2);
				xElement.Add(xElement2);
			}
		}
		foreach (RelatedItem disabledRequiredItem in DisabledRequiredItems)
		{
			XElement xElement3 = new XElement("requireditem");
			if (!disabledRequiredItem.Identifiers.IsEmpty || !RequiredItems.Any())
			{
				disabledRequiredItem.Save(xElement3);
				xElement.Add(xElement3);
			}
		}
		SerializableProperty.SerializeProperties(this, xElement);
		parentElement.Add(xElement);
		return xElement;
	}

	public virtual void Reset()
	{
		SerializableProperties = SerializableProperty.DeserializeProperties(this, originalElement);
		if (this is Pickable)
		{
			canBePicked = true;
		}
		ParseMsg();
		OverrideRequiredItems(originalElement);
	}

	private void OverrideRequiredItems(ContentXElement element)
	{
		Dictionary<RelatedItem.RelationType, List<RelatedItem>> dictionary = new Dictionary<RelatedItem.RelationType, List<RelatedItem>>(RequiredItems);
		RequiredItems.Clear();
		bool returnEmpty = false;
		foreach (ContentXElement item in element.Elements())
		{
			string text = item.Name.ToString().ToLowerInvariant();
			if (!(text == "requireditem") && !(text == "requireditems"))
			{
				continue;
			}
			RelatedItem newRequiredItem = RelatedItem.Load(item, returnEmpty, this.item.Name);
			if (newRequiredItem != null)
			{
				RelatedItem relatedItem = (dictionary.ContainsKey(newRequiredItem.Type) ? dictionary[newRequiredItem.Type].Find((RelatedItem ri) => ri.JoinedIdentifiers == newRequiredItem.JoinedIdentifiers) : null);
				if (relatedItem != null)
				{
					newRequiredItem.StatusEffects = relatedItem.StatusEffects;
					newRequiredItem.Msg = relatedItem.Msg;
					newRequiredItem.IsOptional = relatedItem.IsOptional;
					newRequiredItem.IgnoreInEditor = relatedItem.IgnoreInEditor;
				}
				if (!RequiredItems.ContainsKey(newRequiredItem.Type))
				{
					RequiredItems[newRequiredItem.Type] = new List<RelatedItem>();
				}
				RequiredItems[newRequiredItem.Type].Add(newRequiredItem);
			}
		}
	}

	public virtual void ParseMsg()
	{
		LocalizedString localizedString = TextManager.Get(Msg);
		if (localizedString.Loaded)
		{
			localizedString = TextManager.ParseInputTypes(localizedString);
			DisplayMsg = localizedString;
		}
		else
		{
			DisplayMsg = Msg;
		}
	}

	public virtual bool ValidateEventData(NetEntityEvent.IData data)
	{
		return true;
	}

	protected T ExtractEventData<T>(NetEntityEvent.IData data) where T : IEventData
	{
		if (!TryExtractEventData<T>(data, out var componentData))
		{
			throw new Exception($"Malformed item component state event for {item.Name} (item ID {item.ID}, component type {GetType().Name}): could not extract ComponentData of type {typeof(T).Name}");
		}
		return componentData;
	}

	protected bool TryExtractEventData<T>(NetEntityEvent.IData data, out T componentData)
	{
		componentData = default(T);
		if (data is Item.ComponentStateEventData && ((Item.ComponentStateEventData)(object)data).ComponentData is T val)
		{
			componentData = val;
			return true;
		}
		return false;
	}

	protected AIObjectiveContainItem AIContainItems<T>(ItemContainer container, Character character, AIObjective currentObjective, int itemCount, bool equip, bool removeEmpty, bool spawnItemIfNotFound = false, bool dropItemOnDeselected = false) where T : ItemComponent
	{
		AIObjectiveContainItem containObjective = null;
		AIController aIController = character.AIController;
		HumanAIController aiController = aIController as HumanAIController;
		if (aiController != null)
		{
			containObjective = new AIObjectiveContainItem(character, container.ContainableItemIdentifiers, container, currentObjective.objectiveManager, 1f, spawnItemIfNotFound)
			{
				ItemCount = itemCount,
				Equip = equip,
				RemoveEmpty = removeEmpty,
				GetItemPriority = delegate(Item i)
				{
					if (i.ParentInventory?.Owner is Item && ((Item)i.ParentInventory.Owner).GetComponent<T>() != null)
					{
						return 0f;
					}
					return (!container.ContainsItemsWithSameIdentifier(i)) ? 0.5f : 1f;
				}
			};
			containObjective.Abandoned += delegate
			{
				aiController.IgnoredItems.Add(container.Item);
			};
			if (dropItemOnDeselected)
			{
				currentObjective.Deselected += delegate
				{
					if (containObjective != null && !containObjective.IsCompleted)
					{
						Item itemToContain = containObjective.ItemToContain;
						if (itemToContain != null && character.CanInteractWith(itemToContain, checkLinked: false))
						{
							itemToContain.Drop(character);
						}
					}
				};
			}
			currentObjective.AddSubObjective(containObjective);
		}
		return containObjective;
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
