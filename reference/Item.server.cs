using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.MapCreatures.Behavior;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;

namespace Barotrauma;

internal class Item : MapEntity, IDamageable, ISerializableEntity, IServerSerializable, INetSerializable, IClientSerializable, IIgnorable, ISpatialEntity, IServerPositionSync
{
	private readonly struct DroppedStackEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ImmutableArray<Item> Items;

		public EventType EventType => EventType.DroppedStack;

		public DroppedStackEventData(IEnumerable<Item> items)
		{
			Items = items.Distinct().ToImmutableArray();
		}
	}

	public readonly struct SetHighlightEventData : IEventData, NetEntityEvent.IData
	{
		public readonly bool Highlighted;

		public readonly Color Color;

		public readonly ImmutableArray<Client> TargetClients;

		public EventType EventType => EventType.SetHighlight;

		public SetHighlightEventData(bool highlighted, Color color, IEnumerable<Client>? targetClients)
		{
			Highlighted = highlighted;
			Color = color;
			TargetClients = (targetClients ?? Enumerable.Empty<Client>()).ToImmutableArray();
		}
	}

	public enum EventType
	{
		ComponentState = 0,
		InventoryState = 1,
		Treatment = 2,
		ChangeProperty = 3,
		Combine = 4,
		Status = 5,
		AssignCampaignInteraction = 6,
		ApplyStatusEffect = 7,
		Upgrade = 8,
		ItemStat = 9,
		DroppedStack = 10,
		SetHighlight = 11,
		SwapItem = 12,
		MinValue = 0,
		MaxValue = 12
	}

	public interface IEventData : NetEntityEvent.IData
	{
		EventType EventType { get; }
	}

	public readonly struct ComponentStateEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ItemComponent Component;

		public readonly ItemComponent.IEventData ComponentData;

		public EventType EventType => EventType.ComponentState;

		public ComponentStateEventData(ItemComponent component, ItemComponent.IEventData componentData)
		{
			Component = component;
			ComponentData = componentData;
		}
	}

	public readonly struct InventoryStateEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ItemContainer Component;

		public readonly Range SlotRange;

		public EventType EventType => EventType.InventoryState;

		public InventoryStateEventData(ItemContainer component, Range slotRange)
		{
			Component = component;
			SlotRange = slotRange;
		}
	}

	public readonly struct ChangePropertyEventData : IEventData, NetEntityEvent.IData
	{
		public readonly SerializableProperty SerializableProperty;

		public readonly ISerializableEntity Entity;

		public EventType EventType => EventType.ChangeProperty;

		public ChangePropertyEventData(SerializableProperty serializableProperty, ISerializableEntity entity)
		{
			if (serializableProperty.GetAttribute<Editable>() == null)
			{
				DebugConsole.ThrowError($"Attempted to create {"ChangePropertyEventData"} for the non-editable property {serializableProperty.Name}.");
			}
			SerializableProperty = serializableProperty;
			Entity = entity;
		}
	}

	public readonly struct SetItemStatEventData : IEventData, NetEntityEvent.IData
	{
		public readonly Dictionary<TalentStatIdentifier, float> Stats;

		public EventType EventType => EventType.ItemStat;

		public SetItemStatEventData(Dictionary<TalentStatIdentifier, float> stats)
		{
			Stats = stats;
		}
	}

	private readonly struct ItemStatusEventData : IEventData, NetEntityEvent.IData
	{
		public readonly bool LoadingRound;

		public EventType EventType => EventType.Status;

		public ItemStatusEventData(bool loadingRound)
		{
			LoadingRound = loadingRound;
		}
	}

	private readonly struct AssignCampaignInteractionEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ImmutableArray<Client> TargetClients;

		public EventType EventType => EventType.AssignCampaignInteraction;

		public AssignCampaignInteractionEventData(IEnumerable<Client> targetClients)
		{
			TargetClients = (targetClients ?? Enumerable.Empty<Client>()).ToImmutableArray();
		}
	}

	public readonly struct ApplyStatusEffectEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ActionType ActionType;

		public readonly ItemComponent TargetItemComponent;

		public readonly Character TargetCharacter;

		public readonly Limb TargetLimb;

		public readonly Entity UseTarget;

		public readonly Vector2? WorldPosition;

		public EventType EventType => EventType.ApplyStatusEffect;

		public ApplyStatusEffectEventData(ActionType actionType, ItemComponent targetItemComponent = null, Character targetCharacter = null, Limb targetLimb = null, Entity useTarget = null, Vector2? worldPosition = null)
		{
			ActionType = actionType;
			TargetItemComponent = targetItemComponent;
			TargetCharacter = targetCharacter;
			TargetLimb = targetLimb;
			UseTarget = useTarget;
			WorldPosition = worldPosition;
		}
	}

	private readonly struct UpgradeEventData : IEventData, NetEntityEvent.IData
	{
		public readonly Upgrade Upgrade;

		public EventType EventType => EventType.Upgrade;

		public UpgradeEventData(Upgrade upgrade)
		{
			Upgrade = upgrade;
		}
	}

	private readonly struct SwapItemEventData : IEventData, NetEntityEvent.IData
	{
		public readonly ItemPrefab NewItem;

		public readonly ushort NewId;

		public EventType EventType => EventType.SwapItem;

		public SwapItemEventData(ItemPrefab newItem, ushort newId)
		{
			NewItem = newItem;
			NewId = newId;
		}
	}

	private CoroutineHandle logPropertyChangeCoroutine;

	private readonly Dictionary<Client, CampaignMode.InteractionType> campaignInteractionTypePerClient = new Dictionary<Client, CampaignMode.InteractionType>();

	public static readonly List<Item> ItemList = new List<Item>();

	private static readonly HashSet<Item> _dangerousItems = new HashSet<Item>();

	private static readonly List<Item> _repairableItems = new List<Item>();

	private static readonly List<Item> _cleanableItems = new List<Item>();

	private static readonly HashSet<Item> _deconstructItems = new HashSet<Item>();

	private static readonly List<Item> _sonarVisibleItems = new List<Item>();

	private static readonly List<Item> _turretTargetItems = new List<Item>();

	private static readonly List<Item> _chairItems = new List<Item>();

	public static bool ShowLinks = true;

	private HashSet<Identifier> tags;

	private readonly bool isWire;

	private readonly bool isLogic;

	private Hull currentHull;

	private CampaignMode.InteractionType campaignInteractionType;

	public bool Visible = true;

	private readonly Dictionary<Type, List<ItemComponent>> componentsByType = new Dictionary<Type, List<ItemComponent>>();

	private readonly List<ItemComponent> components;

	private readonly List<ItemComponent> updateableComponents = new List<ItemComponent>();

	private readonly List<IDrawableComponent> drawableComponents;

	private bool hasComponentsToDraw;

	public PhysicsBody body;

	private readonly float originalWaterDragCoefficient;

	private float? overrideWaterDragCoefficient;

	public readonly XElement StaticBodyConfig;

	public List<Fixture> StaticFixtures = new List<Fixture>();

	private bool transformDirty = true;

	private static readonly List<Item> itemsWithPendingConditionUpdates = new List<Item>();

	private float lastSentCondition;

	private float sendConditionUpdateTimer;

	private float prevCondition;

	private float condition;

	private bool inWater;

	private readonly bool hasInWaterStatusEffects;

	private readonly bool hasNotInWaterStatusEffects;

	private Inventory parentInventory;

	private readonly ItemInventory ownInventory;

	private Rectangle defaultRect;

	private readonly Dictionary<string, Connection> connections;

	private readonly List<Repairable> repairables;

	private readonly Quality qualityComponent;

	private ConcurrentQueue<float> impactQueue;

	private readonly bool[] hasStatusEffectsOfType = new bool[Enum.GetValues(typeof(ActionType)).Length];

	private readonly Dictionary<ActionType, List<StatusEffect>> statusEffectLists;

	private readonly float conditionMultiplierCampaign = 1f;

	public Action OnInteract;

	private bool? hasInGameEditableProperties;

	public Character Equipper;

	private Item rootContainer;

	private bool inWaterProofContainer;

	private Item container;

	private string description;

	private string descriptionTag;

	private float impactTolerance;

	public const float SubmarineImpactCooldown = 0.1f;

	public double LastSubmarineImpactTime;

	private float scale = 1f;

	protected Color spriteColor;

	public Color? HighlightColor;

	public bool OnInsertedEffectsAppliedOnPreviousRound;

	private float offsetOnSelectedMultiplier = 1f;

	private float healthMultiplier = 1f;

	private float maxRepairConditionMultiplier = 1f;

	private bool? indestructible;

	private bool? isDangerous;

	public bool UnequipAutomatically = true;

	public bool StolenDuringRound;

	private bool spawnedInCurrentOutpost;

	private bool allowStealing;

	public bool IsSalvageMissionItem;

	private string originalOutpost;

	private bool waterProof;

	private readonly HashSet<InvSlotType> allowedSlots = new HashSet<InvSlotType>();

	public readonly ImmutableArray<ItemInventory> OwnInventories = ImmutableArray<ItemInventory>.Empty;

	public readonly HashSet<ItemPrefab> AvailableSwaps = new HashSet<ItemPrefab>();

	private readonly List<ISerializableEntity> allPropertyObjects = new List<ISerializableEntity>();

	private ItemStatManager statManager;

	public Action<Character> OnDeselect;

	private readonly List<ISerializableEntity> targets = new List<ISerializableEntity>();

	public bool IsActive = true;

	public bool IsInRemoveQueue;

	public static readonly ImmutableArray<(Identifier Input, Identifier Output)> connectionPairs = new(Identifier, Identifier)[8]
	{
		("power_in".ToIdentifier(), "power_out".ToIdentifier()),
		("signal_in1".ToIdentifier(), "signal_out1".ToIdentifier()),
		("signal_in2".ToIdentifier(), "signal_out2".ToIdentifier()),
		("signal_in3".ToIdentifier(), "signal_out3".ToIdentifier()),
		("signal_in4".ToIdentifier(), "signal_out4".ToIdentifier()),
		("signal_in".ToIdentifier(), "signal_out".ToIdentifier()),
		("signal_in1".ToIdentifier(), "signal_out".ToIdentifier()),
		("signal_in2".ToIdentifier(), "signal_out".ToIdentifier())
	}.ToImmutableArray();

	private readonly HashSet<(Signal Signal, Connection Connection)> delayedSignals = new HashSet<(Signal, Connection)>();

	private List<Item> droppedStack;

	private bool isDroppedStackOwner;

	public override Sprite Sprite => base.Prefab?.Sprite;

	public static IReadOnlyCollection<Item> DangerousItems => _dangerousItems;

	public static IReadOnlyCollection<Item> RepairableItems => _repairableItems;

	public static IReadOnlyCollection<Item> CleanableItems => _cleanableItems;

	public static HashSet<Item> DeconstructItems => _deconstructItems;

	public static IReadOnlyCollection<Item> SonarVisibleItems => _sonarVisibleItems;

	public static IReadOnlyCollection<Item> TurretTargetItems => _turretTargetItems;

	public static IReadOnlyCollection<Item> ChairItems => _chairItems;

	public new ItemPrefab Prefab => base.Prefab as ItemPrefab;

	public override ContentPackage ContentPackage => Prefab?.ContentPackage;

	public Hull CurrentHull
	{
		get
		{
			return currentHull;
		}
		set
		{
			currentHull = value;
		}
	}

	public float HullOxygenPercentage => CurrentHull?.OxygenPercentage ?? 0f;

	public CampaignMode.InteractionType CampaignInteractionType => campaignInteractionType;

	public bool FullyInitialized { get; private set; }

	public float WaterDragCoefficient
	{
		get
		{
			return overrideWaterDragCoefficient ?? originalWaterDragCoefficient;
		}
		set
		{
			overrideWaterDragCoefficient = value;
		}
	}

	public BodyType BodyType
	{
		get
		{
			return body?.BodyType ?? BodyType.Dynamic;
		}
		set
		{
			if (body != null)
			{
				body.BodyType = value;
			}
		}
	}

	public Rectangle DefaultRect
	{
		get
		{
			return defaultRect;
		}
		set
		{
			defaultRect = value;
		}
	}

	public Dictionary<Identifier, SerializableProperty> SerializableProperties { get; protected set; }

	private bool HasInGameEditableProperties
	{
		get
		{
			if (!hasInGameEditableProperties.HasValue)
			{
				hasInGameEditableProperties = false;
				if (SerializableProperties.Values.Any((SerializableProperty p) => p.Attributes.OfType<InGameEditable>().Any()))
				{
					hasInGameEditableProperties = true;
				}
				else
				{
					foreach (ItemComponent component in components)
					{
						if (component.AllowInGameEditing && (component.SerializableProperties.Values.Any((SerializableProperty p) => p.Attributes.OfType<InGameEditable>().Any()) || component.SerializableProperties.Values.Any((SerializableProperty p) => p.Attributes.OfType<ConditionallyEditable>().Any((ConditionallyEditable a) => a.IsEditable(this)))))
						{
							hasInGameEditableProperties = true;
							break;
						}
					}
				}
			}
			return hasInGameEditableProperties.Value;
		}
	}

	public bool EditableWhenEquipped { get; set; }

	public Inventory PreviousParentInventory { get; set; }

	public Inventory ParentInventory
	{
		get
		{
			return parentInventory;
		}
		set
		{
			parentInventory = value;
			if (parentInventory != null)
			{
				Container = parentInventory.Owner as Item;
				RemoveFromDroppedStack(allowClientExecute: false);
			}
			PreviousParentInventory = value;
		}
	}

	public Item RootContainer
	{
		get
		{
			return rootContainer;
		}
		private set
		{
			if (value == this)
			{
				DebugConsole.ThrowError($"Attempted to set the item \"{Prefab.Identifier}\" as it's own root container!\n{Environment.StackTrace.CleanupStackTrace()}");
				rootContainer = null;
			}
			else
			{
				rootContainer = value;
			}
		}
	}

	public Item Container
	{
		get
		{
			return container;
		}
		private set
		{
			if (value != container)
			{
				container = value;
				CheckCleanable();
				SetActiveSprite();
				RefreshRootContainer();
			}
		}
	}

	public override string Name => base.Prefab.Name.Value;

	public string Description
	{
		get
		{
			return description ?? base.Prefab.Description.Value;
		}
		set
		{
			description = value;
		}
	}

	[Serialize("", IsPropertySaveable.Yes, "", "", true)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.OnlyByStatusEffectsAndNetwork, true)]
	public string DescriptionTag
	{
		get
		{
			return descriptionTag;
		}
		set
		{
			if (!(value == descriptionTag))
			{
				if (value.IsNullOrEmpty())
				{
					descriptionTag = null;
					description = null;
				}
				else
				{
					description = TextManager.Get(value).Value;
					descriptionTag = value;
				}
				if (FullyInitialized && SerializableProperties != null && SerializableProperties.TryGetValue("DescriptionTag".ToIdentifier(), out var value2))
				{
					GameMain.NetworkMember?.CreateEntityEvent(this, new ChangePropertyEventData(value2, this));
				}
			}
		}
	}

	[Editable]
	[Serialize(false, IsPropertySaveable.Yes, "", "", true)]
	public bool NonInteractable { get; set; }

	[Editable]
	[Serialize(false, IsPropertySaveable.Yes, "When enabled, item is interactable only for characters on non-player teams.", "", true)]
	public bool NonPlayerTeamInteractable { get; set; }

	[ConditionallyEditable(ConditionallyEditable.ConditionType.IsSwappableItem, true)]
	[Serialize(true, IsPropertySaveable.Yes, "", "", true)]
	public bool AllowSwapping { get; set; }

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	public bool PurchasedNewSwap { get; set; }

	public bool IsPlayerTeamInteractable
	{
		get
		{
			if (!NonInteractable)
			{
				return !NonPlayerTeamInteractable;
			}
			return false;
		}
	}

	[ConditionallyEditable(ConditionallyEditable.ConditionType.AllowRotating, true, DecimalCount = 3, ForceShowPlusMinusButtons = true, ValueStep = 0.1f)]
	[Serialize(0f, IsPropertySaveable.Yes, "", "", false)]
	public float Rotation
	{
		get
		{
			return MathHelper.ToDegrees(RotationRad);
		}
		set
		{
			if (Prefab.AllowRotatingInEditor)
			{
				RotationRad = MathUtils.WrapAnglePi(MathHelper.ToRadians(value));
			}
		}
	}

	[Serialize(0f, IsPropertySaveable.Yes, "", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.ReceivesSubmarineImpacts, true, MinValueFloat = 0f, MaxValueFloat = 100f)]
	public float ImpactTolerance
	{
		get
		{
			return impactTolerance;
		}
		set
		{
			impactTolerance = Math.Max(value, 0f);
		}
	}

	[Serialize(0f, IsPropertySaveable.Yes, "The amount of damage the item takes from impacts. Acts as a multiplier on the strength of the impact. Note that ImpactTolerance must be set for impacts to register.", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.ReceivesSubmarineImpacts, true, MinValueFloat = 0f, MaxValueFloat = 100f)]
	public float ImpactDamage { get; set; }

	[Serialize(1f, IsPropertySaveable.Yes, "Probability for impacts to register. Defaults to 1. Note that ImpactTolerance must also be set for impacts to register.", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.ReceivesSubmarineImpacts, true, MinValueFloat = 0f, MaxValueFloat = 1f)]
	public float ImpactDamageProbability { get; set; }

	public float InteractDistance => Prefab.InteractDistance;

	public float InteractPriority => Prefab.InteractPriority;

	public override Vector2 Position
	{
		get
		{
			if (body != null)
			{
				return body.Position;
			}
			return base.Position;
		}
	}

	public override Vector2 SimPosition
	{
		get
		{
			if (body != null)
			{
				return body.SimPosition;
			}
			return ConvertUnits.ToSimUnits(base.Position);
		}
	}

	public Rectangle InteractionRect => base.WorldRect;

	public override float Scale
	{
		get
		{
			return scale;
		}
		set
		{
			if (scale == value)
			{
				return;
			}
			scale = MathHelper.Clamp(value, Prefab.MinScale, Prefab.MaxScale);
			float num = scale / base.Prefab.Scale;
			if (!base.ResizeHorizontal || !base.ResizeVertical)
			{
				int width = (base.ResizeHorizontal ? rect.Width : ((int)((float)defaultRect.Width * num)));
				int height = (base.ResizeVertical ? rect.Height : ((int)((float)defaultRect.Height * num)));
				Rect = new Rectangle(rect.X, rect.Y, width, height);
			}
			if (body != null)
			{
				if (FullyInitialized)
				{
					Screen selected = Screen.Selected;
					if (selected != null && selected.IsEditor)
					{
						UpdateTransform();
					}
				}
				else
				{
					body.SetTransformIgnoreContacts(ConvertUnits.ToSimUnits(base.Position), body.Rotation);
				}
			}
			if (components == null)
			{
				return;
			}
			foreach (ItemComponent component in components)
			{
				component.OnScaleChanged();
			}
		}
	}

	public float PositionUpdateInterval { get; set; } = float.PositiveInfinity;

	public Sprite OverrideInventorySprite { get; set; }

	[Editable]
	[Serialize("1.0,1.0,1.0,1.0", IsPropertySaveable.Yes, "", "", false)]
	public Color SpriteColor
	{
		get
		{
			return spriteColor;
		}
		set
		{
			spriteColor = value;
		}
	}

	[Serialize("1.0,1.0,1.0,1.0", IsPropertySaveable.Yes, "", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.Pickable, true)]
	public Color InventoryIconColor { get; protected set; }

	[Serialize("1.0,1.0,1.0,1.0", IsPropertySaveable.Yes, "Changes the color of the item this item is contained inside. Only has an effect if either of the UseContainedSpriteColor or UseContainedInventoryIconColor property of the container is set to true.", "", false)]
	[ConditionallyEditable(ConditionallyEditable.ConditionType.Pickable, true)]
	public Color ContainerColor { get; protected set; }

	public Identifier ContainerIdentifier => Container?.Prefab.Identifier ?? ParentInventory?.Owner?.ToIdentifier() ?? Identifier.Empty;

	public bool IsContained => parentInventory != null;

	public float Speed
	{
		get
		{
			if (body != null && body.PhysEnabled)
			{
				return body.LinearVelocity.Length();
			}
			if (ParentInventory?.Owner is Character character)
			{
				return character.AnimController.MainLimb.LinearVelocity.Length();
			}
			if (container != null)
			{
				return container.Speed;
			}
			return 0f;
		}
	}

	[Serialize("", IsPropertySaveable.Yes, "", "", false)]
	public string SonarLabel
	{
		get
		{
			return base.AiTarget?.SonarLabel?.Value ?? "";
		}
		set
		{
			if (base.AiTarget != null)
			{
				string text = ((!string.IsNullOrEmpty(value) && value.Length > 250) ? value.Substring(250) : value);
				base.AiTarget.SonarLabel = TextManager.Get(text).Fallback(text);
			}
		}
	}

	public bool PhysicsBodyActive
	{
		get
		{
			if (body != null)
			{
				return body.Enabled;
			}
			return false;
		}
	}

	[Serialize(0f, IsPropertySaveable.No, "", "", false)]
	public new float SoundRange
	{
		get
		{
			if (aiTarget != null)
			{
				return aiTarget.SoundRange;
			}
			return 0f;
		}
		set
		{
			if (aiTarget != null)
			{
				aiTarget.SoundRange = Math.Max(0f, value);
			}
		}
	}

	[Serialize(0f, IsPropertySaveable.No, "", "", false)]
	public new float SightRange
	{
		get
		{
			if (aiTarget != null)
			{
				return aiTarget.SightRange;
			}
			return 0f;
		}
		set
		{
			if (aiTarget != null)
			{
				aiTarget.SightRange = Math.Max(0f, value);
			}
		}
	}

	[Serialize(false, IsPropertySaveable.No, "", "", false)]
	public bool IsShootable { get; set; }

	[Serialize(false, IsPropertySaveable.No, "", "", false)]
	public bool RequireAimToUse { get; set; }

	[Serialize(true, IsPropertySaveable.No, "", "", false)]
	public bool RequireAimToSecondaryUse { get; set; }

	public bool DontCleanUp { get; set; }

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	public bool OnInsertedEffectsApplied { get; set; }

	public Color Color => spriteColor;

	public bool IsFullCondition { get; private set; }

	public float MaxCondition { get; private set; }

	public float ConditionPercentage { get; private set; }

	public float ConditionPercentageRelativeToDefaultMaxCondition
	{
		get
		{
			float total = MaxCondition / MaxRepairConditionMultiplier;
			return MathUtils.Percentage(Condition, total);
		}
	}

	[Serialize(1f, IsPropertySaveable.No, "", "", false)]
	public float OffsetOnSelectedMultiplier
	{
		get
		{
			return offsetOnSelectedMultiplier;
		}
		set
		{
			offsetOnSelectedMultiplier = value;
		}
	}

	[Serialize(1f, IsPropertySaveable.Yes, "Multiply the maximum condition by this value", "", false)]
	public float HealthMultiplier
	{
		get
		{
			return healthMultiplier;
		}
		set
		{
			float conditionPercentage = ConditionPercentage;
			healthMultiplier = MathHelper.Clamp(value, 0f, float.PositiveInfinity);
			RecalculateConditionValues();
			condition = MaxCondition * conditionPercentage / 100f;
			RecalculateConditionValues();
		}
	}

	[Serialize(1f, IsPropertySaveable.Yes, "", "", false)]
	public float MaxRepairConditionMultiplier
	{
		get
		{
			return maxRepairConditionMultiplier;
		}
		set
		{
			maxRepairConditionMultiplier = MathHelper.Clamp(value, 0f, float.PositiveInfinity);
			RecalculateConditionValues();
		}
	}

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	public bool HasBeenInstantiatedOnce { get; set; }

	[Serialize(float.NaN, IsPropertySaveable.No, "", "", false)]
	[Editable]
	public float Condition
	{
		get
		{
			return condition;
		}
		set
		{
			SetCondition(value, isNetworkEvent: false);
		}
	}

	private double ConditionLastUpdated { get; set; }

	private float LastConditionChange { get; set; }

	public bool ConditionIncreasedRecently
	{
		get
		{
			if (Timing.TotalTime < ConditionLastUpdated + 1.0)
			{
				return LastConditionChange > 0f;
			}
			return false;
		}
	}

	public float Health => condition;

	public bool Indestructible
	{
		get
		{
			return indestructible ?? Prefab.Indestructible;
		}
		set
		{
			indestructible = value;
		}
	}

	public bool AllowDeconstruct { get; set; }

	public bool IsDangerous
	{
		get
		{
			return isDangerous ?? Prefab.IsDangerous;
		}
		set
		{
			isDangerous = value;
			if (!value)
			{
				_dangerousItems.Remove(this);
			}
			else
			{
				_dangerousItems.Add(this);
			}
		}
	}

	[Editable]
	[Serialize(false, IsPropertySaveable.Yes, "When enabled will prevent the item from taking damage from all sources", "", false)]
	public bool InvulnerableToDamage { get; set; }

	public bool Illegitimate
	{
		get
		{
			if (!AllowStealing)
			{
				return SpawnedInCurrentOutpost;
			}
			return false;
		}
	}

	public bool SpawnedInCurrentOutpost
	{
		get
		{
			return spawnedInCurrentOutpost;
		}
		set
		{
			if (!spawnedInCurrentOutpost && value)
			{
				OriginalOutpost = GameMain.GameSession?.LevelData?.Seed;
			}
			spawnedInCurrentOutpost = value;
		}
	}

	[Serialize(true, IsPropertySaveable.Yes, "Determined by where/how the item originally spawned. If ItemPrefab.AllowStealing is true, stealing the item is always allowed.", "", true)]
	public bool AllowStealing
	{
		get
		{
			if (!allowStealing)
			{
				return Prefab.AllowStealingAlways;
			}
			return true;
		}
		set
		{
			allowStealing = value;
		}
	}

	[Serialize("", IsPropertySaveable.Yes, "", "", true)]
	public string OriginalOutpost
	{
		get
		{
			return originalOutpost;
		}
		set
		{
			originalOutpost = value;
			if (!string.IsNullOrEmpty(value))
			{
				GameSession gameSession = GameMain.GameSession;
				if (gameSession != null && gameSession.LevelData?.Type == LevelData.LevelType.Outpost && GameMain.GameSession?.LevelData?.Seed == value)
				{
					spawnedInCurrentOutpost = true;
				}
			}
		}
	}

	[Editable]
	[Serialize("", IsPropertySaveable.Yes, "", "", false)]
	public string Tags
	{
		get
		{
			return tags.ConvertToString();
		}
		set
		{
			tags.Clear();
			base.Prefab.Tags.ForEach(delegate(Identifier t)
			{
				tags.Add(t);
			});
			tags = tags.Union(value.ToIdentifiers()).ToHashSet();
		}
	}

	[Serialize(false, IsPropertySaveable.No, "", "", false)]
	public bool FireProof { get; private set; }

	[Serialize(false, IsPropertySaveable.No, "", "", false)]
	public bool WaterProof
	{
		get
		{
			return waterProof;
		}
		private set
		{
			if (waterProof == value)
			{
				return;
			}
			waterProof = value;
			foreach (Item containedItem in ContainedItems)
			{
				containedItem.RefreshInWaterProofContainer();
			}
		}
	}

	public bool UseInHealthInterface => Prefab.UseInHealthInterface;

	public int Quality
	{
		get
		{
			return qualityComponent?.QualityLevel ?? 0;
		}
		set
		{
			if (qualityComponent != null)
			{
				qualityComponent.QualityLevel = value;
			}
		}
	}

	public bool InWater
	{
		get
		{
			if (body != null && body.Enabled)
			{
				return inWater;
			}
			if (hasInWaterStatusEffects)
			{
				return inWater;
			}
			return IsInWater();
		}
	}

	public List<Connection> LastSentSignalRecipients { get; private set; } = new List<Connection>(20);

	public ContentPath ConfigFilePath => Prefab.ContentFile.Path;

	public IEnumerable<InvSlotType> AllowedSlots => allowedSlots;

	public List<Connection> Connections => GetComponent<ConnectionPanel>()?.Connections;

	public IEnumerable<Item> ContainedItems
	{
		get
		{
			if (OwnInventories.Length < 2)
			{
				if (OwnInventory == null)
				{
					yield break;
				}
				foreach (Item allItem in OwnInventory.AllItems)
				{
					yield return allItem;
				}
				yield break;
			}
			ImmutableArray<ItemInventory>.Enumerator enumerator2 = OwnInventories.GetEnumerator();
			while (enumerator2.MoveNext())
			{
				ItemInventory current = enumerator2.Current;
				foreach (Item allItem2 in current.AllItems)
				{
					yield return allItem2;
				}
			}
		}
	}

	public ItemInventory OwnInventory => ownInventory;

	[Editable]
	[Serialize(false, IsPropertySaveable.Yes, "Enable if you want to display the item HUD side by side with another item's HUD, when linked together. Disclaimer: It's possible or even likely that the views block each other, if they were not designed to be viewed together!", "", false)]
	public bool DisplaySideBySideWhenLinked { get; set; }

	public List<Repairable> Repairables => repairables;

	public List<ItemComponent> Components => components;

	public override bool Linkable => Prefab.Linkable;

	public float WorldPositionX => WorldPosition.X;

	public float WorldPositionY => WorldPosition.Y;

	public float PositionX
	{
		get
		{
			return Position.X;
		}
		private set
		{
			Move(new Vector2(value * Scale, 0f));
		}
	}

	public float PositionY
	{
		get
		{
			return Position.Y;
		}
		private set
		{
			Move(new Vector2(0f, value * Scale));
		}
	}

	public BallastFloraBranch Infector { get; set; }

	public ItemPrefab PendingItemSwap { get; set; }

	public IReadOnlyList<ISerializableEntity> AllPropertyObjects => allPropertyObjects;

	public bool OrderedToBeIgnored { get; set; }

	public bool HasBallastFloraInHull => CurrentHull?.BallastFlora != null;

	public bool IsClaimedByBallastFlora
	{
		get
		{
			if (CurrentHull?.BallastFlora == null)
			{
				return false;
			}
			return CurrentHull.BallastFlora.ClaimedTargets.Contains(this);
		}
	}

	public bool InPlayerSubmarine => (base.Submarine?.Info)?.IsPlayer ?? false;

	public bool InBeaconStation
	{
		get
		{
			SubmarineInfo submarineInfo = base.Submarine?.Info;
			if (submarineInfo != null)
			{
				return submarineInfo.Type == SubmarineType.BeaconStation;
			}
			return false;
		}
	}

	public bool IsLadder { get; }

	public bool IsSecondaryItem { get; }

	public ItemStatManager StatManager
	{
		get
		{
			if (statManager == null)
			{
				statManager = new ItemStatManager(this);
			}
			return statManager;
		}
	}

	public float LastEatenTime { get; set; }

	public IEnumerable<Item> DroppedStack
	{
		get
		{
			IEnumerable<Item> enumerable = droppedStack;
			return enumerable ?? Enumerable.Empty<Item>();
		}
	}

	public void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData extraData = null)
	{
		if (extraData == null)
		{
			throw error("event data was null");
		}
		if (!(extraData is IEventData eventData))
		{
			throw error("event data was of the wrong type (\"" + extraData.GetType().Name + "\")");
		}
		msg.WriteRangedInteger((int)eventData.EventType, 0, 12);
		if (!(eventData is ComponentStateEventData componentStateEventData))
		{
			if (!(eventData is InventoryStateEventData inventoryData))
			{
				if (!(eventData is ItemStatusEventData itemStatusEventData))
				{
					if (!(eventData is AssignCampaignInteractionEventData assignCampaignInteractionEventData))
					{
						if (!(eventData is ApplyStatusEffectEventData { ActionType: var actionType, TargetItemComponent: var targetItemComponent, TargetLimb: var targetLimb, WorldPosition: var worldPosition, TargetCharacter: var character } applyStatusEffectEventData))
						{
							if (eventData is ChangePropertyEventData extraData2)
							{
								try
								{
									WritePropertyChange(msg, extraData2, !GameMain.NetworkMember.IsServer);
									return;
								}
								catch (Exception ex)
								{
									throw new Exception($"Failed to write a ChangeProperty network event for the item \"{Name}\" ({ex.Message})");
								}
							}
							if (eventData is SetItemStatEventData setItemStatEventData)
							{
								msg.WriteByte((byte)setItemStatEventData.Stats.Count);
								{
									foreach (var (serializableStruct, val) in setItemStatEventData.Stats)
									{
										msg.WriteNetSerializableStruct(serializableStruct);
										msg.WriteSingle(val);
									}
									return;
								}
							}
							if (eventData is UpgradeEventData { Upgrade: var upgrade })
							{
								Dictionary<ISerializableEntity, PropertyReference[]> targetComponents = upgrade.TargetComponents;
								msg.WriteIdentifier(upgrade.Identifier);
								msg.WriteByte((byte)upgrade.Level);
								msg.WriteByte((byte)targetComponents.Count);
								{
									foreach (var (_, array2) in upgrade.TargetComponents)
									{
										msg.WriteByte((byte)array2.Length);
										PropertyReference[] array3 = array2;
										foreach (PropertyReference propertyReference in array3)
										{
											object originalValue = propertyReference.OriginalValue;
											msg.WriteSingle((float)(originalValue ?? ((object)(-1))));
										}
									}
									return;
								}
							}
							if (!(eventData is DroppedStackEventData droppedStackEventData))
							{
								if (!(eventData is SetHighlightEventData setHighlightEventData))
								{
									if (eventData is SwapItemEventData swapItemEventData)
									{
										msg.WriteUInt16(swapItemEventData.NewId);
										msg.WriteUInt32(swapItemEventData.NewItem.UintIdentifier);
										return;
									}
									throw error("Unsupported event type " + eventData.GetType().Name);
								}
								bool flag = setHighlightEventData.TargetClients.IsEmpty || setHighlightEventData.TargetClients.Contains(c);
								msg.WriteBoolean(flag);
								if (flag)
								{
									msg.WriteBoolean(setHighlightEventData.Highlighted);
									if (setHighlightEventData.Highlighted)
									{
										msg.WriteColorR8G8B8A8(setHighlightEventData.Color);
									}
								}
							}
							else
							{
								msg.WriteRangedInteger(droppedStackEventData.Items.Length, 0, 63);
								ImmutableArray<Item>.Enumerator enumerator3 = droppedStackEventData.Items.GetEnumerator();
								while (enumerator3.MoveNext())
								{
									Item current = enumerator3.Current;
									msg.WriteUInt16(current.ID);
								}
							}
						}
						else
						{
							if (character != null && character.Removed)
							{
								character = null;
							}
							byte val2 = ((targetLimb != null && character != null) ? ((byte)Array.IndexOf(character.AnimController.Limbs, targetLimb)) : byte.MaxValue);
							msg.WriteRangedInteger((int)actionType, 0, Enum.GetValues(typeof(ActionType)).Length - 1);
							msg.WriteByte((byte)((targetItemComponent == null) ? 255u : ((uint)components.IndexOf(targetItemComponent))));
							msg.WriteUInt16(applyStatusEffectEventData.TargetCharacter?.ID ?? 0);
							msg.WriteByte(val2);
							msg.WriteUInt16(applyStatusEffectEventData.UseTarget?.ID ?? 0);
							msg.WriteBoolean(worldPosition.HasValue);
							if (worldPosition.HasValue)
							{
								msg.WriteSingle(worldPosition.Value.X);
								msg.WriteSingle(worldPosition.Value.Y);
							}
						}
					}
					else
					{
						bool flag2 = assignCampaignInteractionEventData.TargetClients == null || assignCampaignInteractionEventData.TargetClients.IsEmpty || assignCampaignInteractionEventData.TargetClients.Contains(c);
						msg.WriteBoolean(flag2);
						if (flag2)
						{
							msg.WriteByte((byte)CampaignInteractionType);
						}
					}
				}
				else
				{
					msg.WriteBoolean(itemStatusEventData.LoadingRound);
					msg.WriteSingle(condition);
				}
			}
			else
			{
				int num2 = components.IndexOf(inventoryData.Component);
				if (num2 < 0)
				{
					throw error($"container index out of range ({num2})");
				}
				if (!(components[num2] is ItemContainer itemContainer))
				{
					throw error("component \"" + components[num2]?.ToString() + "\" is not server serializable");
				}
				msg.WriteRangedInteger(num2, 0, components.Count - 1);
				msg.WriteUInt16(GameMain.Server.EntityEventManager.Events.Last()?.ID ?? 0);
				itemContainer.Inventory.ServerEventWrite(msg, c, inventoryData);
			}
		}
		else
		{
			int num3 = components.IndexOf(componentStateEventData.Component);
			if (num3 < 0)
			{
				throw error($"component index out of range ({num3})");
			}
			if (!(components[num3] is IServerSerializable serverSerializable))
			{
				throw error($"component \"{components[num3]}\" is not server serializable");
			}
			msg.WriteRangedInteger(num3, 0, components.Count - 1);
			serverSerializable.ServerEventWrite(msg, c, extraData);
		}
		Exception error(string reason)
		{
			string message = "Failed to write a network event for the item \"" + Name + "\" - " + reason;
			GameAnalyticsManager.AddErrorEventOnce("Item.ServerWrite:" + Name, GameAnalyticsManager.ErrorSeverity.Error, message);
			return new Exception(message);
		}
	}

	public void ServerEventRead(IReadMessage msg, Client c)
	{
		EventType eventType = (EventType)msg.ReadRangedInteger(0, 12);
		c.KickAFKTimer = 0f;
		switch (eventType)
		{
		case EventType.ComponentState:
		{
			int index2 = msg.ReadRangedInteger(0, components.Count - 1);
			(components[index2] as IClientSerializable).ServerEventRead(msg, c);
			break;
		}
		case EventType.InventoryState:
		{
			int index = msg.ReadRangedInteger(0, components.Count - 1);
			(components[index] as ItemContainer).Inventory.ServerEventRead(msg, c);
			break;
		}
		case EventType.Treatment:
		{
			if (c.Character == null || !c.Character.CanInteractWith(this))
			{
				break;
			}
			ushort iD2 = msg.ReadUInt16();
			byte b = msg.ReadByte();
			if (HealingCooldown.IsOnCooldown(c) || !(Entity.FindEntityByID(iD2) is Character character) || (character != c.Character && c.Character.SelectedCharacter != character))
			{
				break;
			}
			HealingCooldown.SetCooldown(c);
			Limb targetLimb = ((b < character.AnimController.Limbs.Length) ? character.AnimController.Limbs[b] : null);
			if (ContainedItems == null || ContainedItems.All((Item i) => i == null))
			{
				GameServer.Log(GameServer.CharacterLogName(c.Character) + " used item " + Name, ServerLog.MessageType.ItemInteraction);
			}
			else
			{
				GameServer.Log($"{GameServer.CharacterLogName(c.Character)} used item {Name} (contained items: {string.Join(", ", ContainedItems.Select((Item i) => i.Name))})", ServerLog.MessageType.ItemInteraction);
			}
			ApplyTreatment(c.Character, character, targetLimb);
			break;
		}
		case EventType.ChangeProperty:
			ReadPropertyChange(msg, GameMain.NetworkMember.IsServer, c);
			break;
		case EventType.Combine:
		{
			ushort iD = msg.ReadUInt16();
			if (Entity.FindEntityByID(iD) is Item item && c.Character.CanInteractWith(this) && c.Character.CanInteractWith(item))
			{
				Combine(item, c.Character);
			}
			break;
		}
		}
	}

	public void WriteSpawnData(IWriteMessage msg, ushort entityID, ushort originalInventoryID, byte originalItemContainerIndex, int originalSlotIndex)
	{
		if (GameMain.Server == null)
		{
			return;
		}
		msg.WriteString(Prefab.OriginalName);
		msg.WriteIdentifier(Prefab.Identifier);
		msg.WriteBoolean(Description != base.Prefab.Description);
		if (Description != base.Prefab.Description)
		{
			msg.WriteString(Description);
		}
		msg.WriteUInt16(entityID);
		if (ParentInventory == null || ParentInventory.Owner == null || originalInventoryID == 0)
		{
			msg.WriteUInt16(0);
			msg.WriteSingle(Position.X);
			msg.WriteSingle(Position.Y);
			msg.WriteRangedSingle((body == null) ? 0f : MathUtils.WrapAngleTwoPi(body.Rotation), 0f, (float)Math.PI * 2f, 8);
			msg.WriteUInt16((ushort)((base.Submarine != null) ? base.Submarine.ID : 0));
		}
		else
		{
			msg.WriteUInt16(originalInventoryID);
			msg.WriteByte(originalItemContainerIndex);
			msg.WriteByte((originalSlotIndex < 0) ? byte.MaxValue : ((byte)originalSlotIndex));
		}
		msg.WriteBoolean(OnInsertedEffectsAppliedOnPreviousRound);
		msg.WriteByte((byte)((body != null) ? ((byte)body.BodyType) : 0));
		msg.WriteBoolean(SpawnedInCurrentOutpost);
		msg.WriteBoolean(AllowStealing);
		msg.WriteRangedInteger(Quality, 0, 3);
		byte b = 0;
		IdCard idCard = null;
		using (IEnumerator<WifiComponent> enumerator = GetComponents<WifiComponent>().GetEnumerator())
		{
			if (enumerator.MoveNext())
			{
				WifiComponent current = enumerator.Current;
				b = (byte)current.TeamID;
			}
		}
		if (b == 0)
		{
			using IEnumerator<IdCard> enumerator2 = GetComponents<IdCard>().GetEnumerator();
			if (enumerator2.MoveNext())
			{
				IdCard current2 = enumerator2.Current;
				b = (byte)current2.TeamID;
				idCard = current2;
			}
		}
		msg.WriteByte(b);
		bool flag = idCard != null;
		msg.WriteBoolean(flag);
		if (flag)
		{
			msg.WriteInt32(idCard.SubmarineSpecificID);
			msg.WriteString(idCard.OwnerName);
			msg.WriteString(idCard.OwnerTags);
			msg.WriteByte((byte)Math.Max(0, idCard.OwnerBeardIndex + 1));
			msg.WriteByte((byte)Math.Max(0, idCard.OwnerHairIndex + 1));
			msg.WriteByte((byte)Math.Max(0, idCard.OwnerMoustacheIndex + 1));
			msg.WriteByte((byte)Math.Max(0, idCard.OwnerFaceAttachmentIndex + 1));
			msg.WriteColorR8G8B8(idCard.OwnerHairColor);
			msg.WriteColorR8G8B8(idCard.OwnerFacialHairColor);
			msg.WriteColorR8G8B8(idCard.OwnerSkinColor);
			msg.WriteIdentifier(idCard.OwnerJobId);
			msg.WriteByte((byte)idCard.OwnerSheetIndex.X);
			msg.WriteByte((byte)idCard.OwnerSheetIndex.Y);
		}
		bool flag2 = tags.Count != base.Prefab.Tags.Count || !tags.All((Identifier t) => base.Prefab.Tags.Contains(t));
		msg.WriteBoolean(flag2);
		if (flag2)
		{
			IEnumerable<Identifier> splitTags = Tags.ToIdentifiers();
			msg.WriteString(string.Join(',', splitTags.Where((Identifier t) => !base.Prefab.Tags.Contains(t))));
			msg.WriteString(string.Join(',', base.Prefab.Tags.Where((Identifier t) => !splitTags.Contains(t))));
		}
		NameTag component = GetComponent<NameTag>();
		msg.WriteBoolean(component != null);
		if (component != null)
		{
			msg.WriteString(component.WrittenName ?? "");
		}
	}

	public float GetPositionUpdateInterval(Client recipient)
	{
		if (PositionUpdateInterval == float.PositiveInfinity || body == null || parentInventory != null)
		{
			return float.PositiveInfinity;
		}
		if (recipient.Character == null || recipient.Character.IsDead)
		{
			return Math.Max(PositionUpdateInterval, 0.5f);
		}
		float num = Vector2.DistanceSquared(recipient.Character.WorldPosition, WorldPosition);
		if (num > 400000000f)
		{
			return float.PositiveInfinity;
		}
		if (num > 100000000f)
		{
			return PositionUpdateInterval * 10f;
		}
		if (num > 1000000f)
		{
			return PositionUpdateInterval * 2f;
		}
		return PositionUpdateInterval;
	}

	public void ServerWritePosition(ReadWriteMessage tempBuffer, Client c)
	{
		body.ServerWrite(tempBuffer);
	}

	public void CreateServerEvent<T>(T ic) where T : ItemComponent, IServerSerializable
	{
		CreateServerEvent(ic, ic.ServerGetEventData());
	}

	public void CreateServerEvent<T>(T ic, ItemComponent.IEventData extraData) where T : ItemComponent, IServerSerializable
	{
		if (GameMain.Server == null)
		{
			return;
		}
		if (!ItemList.Contains(this))
		{
			string text = "Attempted to create a network event for an item (" + Name + ") that hasn't been fully initialized yet.\n" + Environment.StackTrace.CleanupStackTrace();
			DebugConsole.ThrowError(text);
			GameAnalyticsManager.AddErrorEventOnce("Item.CreateServerEvent:EventForUninitializedItem" + Name + ID, GameAnalyticsManager.ErrorSeverity.Error, text);
		}
		else if (components.Contains(ic))
		{
			ComponentStateEventData componentStateEventData = new ComponentStateEventData(ic, extraData);
			if (!ic.ValidateEventData(componentStateEventData))
			{
				string message = $"Server-side component event creation for the item \"{Prefab.Identifier}\" failed: {typeof(T).Name}.{"ValidateEventData"} returned false. Data: {extraData?.GetType().ToString() ?? "null"}";
				GameAnalyticsManager.AddErrorEventOnce($"Item.CreateServerEvent:ValidateEventData:{Prefab.Identifier}", GameAnalyticsManager.ErrorSeverity.Error, message);
				throw new Exception(message);
			}
			GameMain.Server.CreateEntityEvent(this, componentStateEventData);
		}
	}

	public void AssignCampaignInteractionType(CampaignMode.InteractionType interactionType, IEnumerable<Client> targetClients = null)
	{
		if (campaignInteractionType != interactionType)
		{
			campaignInteractionType = interactionType;
			AssignCampaignInteractionTypeProjSpecific(campaignInteractionType, targetClients);
		}
	}

	private void AssignCampaignInteractionTypeProjSpecific(CampaignMode.InteractionType interactionType, IEnumerable<Client> targetClients)
	{
		if (base.Removed)
		{
			return;
		}
		if (targetClients == null || targetClients.None())
		{
			campaignInteractionTypePerClient.Clear();
		}
		else
		{
			foreach (Client targetClient in targetClients)
			{
				campaignInteractionTypePerClient[targetClient] = interactionType;
			}
		}
		GameMain.NetworkMember.CreateEntityEvent(this, new AssignCampaignInteractionEventData(targetClients));
	}

	public void ResetWaterDragCoefficient()
	{
		overrideWaterDragCoefficient = null;
	}

	public bool IsInteractable(Character character)
	{
		if (base.IsHidden)
		{
			return false;
		}
		if (character != null && character.IsOnPlayerTeam)
		{
			return IsPlayerTeamInteractable;
		}
		return !NonInteractable;
	}

	public override string ToString()
	{
		return (Name.IsNullOrEmpty() ? ((object)Prefab.Identifier) : Name)?.ToString() + " (ID: " + ID + ")";
	}

	public bool IgnoreByAI(Character character)
	{
		if (!HasTag(Barotrauma.Tags.IgnoredByAI))
		{
			if (OrderedToBeIgnored)
			{
				return character.IsOnPlayerTeam;
			}
			return false;
		}
		return true;
	}

	public Item(ItemPrefab itemPrefab, Vector2 position, Submarine submarine, ushort id = 0, bool callOnItemLoaded = true)
		: this(new Rectangle((int)(position.X - itemPrefab.Sprite.size.X / 2f * itemPrefab.Scale), (int)(position.Y + itemPrefab.Sprite.size.Y / 2f * itemPrefab.Scale), (int)(itemPrefab.Sprite.size.X * itemPrefab.Scale), (int)(itemPrefab.Sprite.size.Y * itemPrefab.Scale)), itemPrefab, submarine, callOnItemLoaded, id)
	{
	}

	public Item(Rectangle newRect, ItemPrefab itemPrefab, Submarine submarine, bool callOnItemLoaded = true, ushort id = 0)
		: base(itemPrefab, submarine, id)
	{
		spriteColor = base.Prefab.SpriteColor;
		components = new List<ItemComponent>();
		drawableComponents = new List<IDrawableComponent>();
		hasComponentsToDraw = false;
		tags = new HashSet<Identifier>();
		repairables = new List<Repairable>();
		defaultRect = newRect;
		rect = newRect;
		condition = (MaxCondition = (prevCondition = Prefab.Health));
		ConditionPercentage = 100f;
		lastSentCondition = condition;
		AllowDeconstruct = itemPrefab.AllowDeconstruct;
		allPropertyObjects.Add(this);
		ContentXElement a = itemPrefab.ConfigElement;
		if (a == (ContentXElement)null)
		{
			return;
		}
		SerializableProperties = SerializableProperty.DeserializeProperties(this, a);
		if (submarine == null || !submarine.Loading)
		{
			FindHull();
		}
		SetActiveSprite();
		ContentXElement contentXElement = null;
		foreach (ContentXElement item2 in a.Elements())
		{
			switch (item2.Name.ToString().ToLowerInvariant())
			{
			case "body":
			{
				contentXElement = item2;
				float num2 = item2.GetAttributeFloat("density", 10f);
				float attributeFloat = item2.GetAttributeFloat("mindensity", num2);
				float attributeFloat2 = item2.GetAttributeFloat("maxdensity", num2);
				if (attributeFloat < attributeFloat2)
				{
					Random random = new Random(ID);
					num2 = MathHelper.Lerp(attributeFloat, attributeFloat2, (float)random.NextDouble());
				}
				string attributeString = item2.GetAttributeString("collisioncategory", null);
				Category category = Category.Cat5;
				Category category2 = Category.Cat1 | Category.Cat3 | Category.Cat8 | Category.Cat9;
				if ((Prefab.DamagedByProjectiles || Prefab.DamagedByMeleeWeapons || Prefab.DamagedByRepairTools) && Condition > 0f)
				{
					category = Category.Cat2;
					category2 |= Category.Cat7;
				}
				if (attributeString != null)
				{
					if (!Physics.TryParseCollisionCategory(attributeString, out var category3))
					{
						DebugConsole.ThrowError("Invalid collision category in item \"" + Name + "\" (" + attributeString + ")", null, a.ContentPackage);
					}
					else
					{
						category = category3;
						if (category3.HasFlag(Category.Cat2))
						{
							category |= Category.Cat7;
						}
					}
				}
				body = new PhysicsBody(item2, ConvertUnits.ToSimUnits(Position), Scale, num2, category, category2, findNewContacts: false);
				body.FarseerBody.AngularDamping = item2.GetAttributeFloat("angulardamping", 0.2f);
				body.FarseerBody.LinearDamping = item2.GetAttributeFloat("lineardamping", 0.1f);
				body.UserData = this;
				break;
			}
			case "staticbody":
				StaticBodyConfig = item2;
				break;
			case "aitarget":
				aiTarget = new AITarget(this, item2);
				break;
			default:
			{
				ItemComponent itemComponent = ItemComponent.Load(item2, this);
				if (itemComponent != null)
				{
					AddComponent(itemComponent);
				}
				break;
			}
			case "trigger":
			case "upgrade":
			case "inventoryicon":
			case "upgrademodule":
			case "swappableitem":
			case "deconstruct":
			case "minimapicon":
			case "upgradepreviewsprite":
			case "skillrequirementhint":
			case "levelcommonness":
			case "containedsprite":
			case "upgradeoverride":
			case "fabricable":
			case "fabricableitem":
			case "infectedsprite":
			case "sprite":
			case "brokensprite":
			case "decorativesprite":
			case "price":
			case "suitabletreatment":
			case "fabricate":
			case "preferredcontainer":
			case "damagedinfectedsprite":
				break;
			}
		}
		foreach (ItemComponent component3 in components)
		{
			if (component3 is Pickable pickable)
			{
				foreach (InvSlotType allowedSlot in pickable.AllowedSlots)
				{
					allowedSlots.Add(allowedSlot);
				}
			}
			if (component3 is Repairable item)
			{
				repairables.Add(item);
			}
			if (component3 is IDrawableComponent && component3.Drawable)
			{
				drawableComponents.Add(component3 as IDrawableComponent);
				hasComponentsToDraw = true;
			}
			if (component3.statusEffectLists == null || component3.InheritStatusEffects)
			{
				continue;
			}
			if (statusEffectLists == null)
			{
				statusEffectLists = new Dictionary<ActionType, List<StatusEffect>>();
			}
			foreach (List<StatusEffect> value2 in component3.statusEffectLists.Values)
			{
				ActionType type = value2.First().type;
				if (!statusEffectLists.TryGetValue(type, out var value))
				{
					value = new List<StatusEffect>();
					statusEffectLists.Add(type, value);
					hasStatusEffectsOfType[(int)type] = true;
				}
				foreach (StatusEffect item3 in value2)
				{
					value.Add(item3);
				}
			}
		}
		hasInWaterStatusEffects = hasStatusEffectsOfType[12];
		hasNotInWaterStatusEffects = hasStatusEffectsOfType[13];
		if (body != null)
		{
			body.Submarine = submarine;
			originalWaterDragCoefficient = contentXElement.GetAttributeFloat("waterdragcoefficient", 5f);
		}
		ConnectionPanel component = GetComponent<ConnectionPanel>();
		if (component != null)
		{
			connections = new Dictionary<string, Connection>();
			foreach (Connection connection in component.Connections)
			{
				if (!connections.ContainsKey(connection.Name))
				{
					connections.Add(connection.Name, connection);
				}
			}
		}
		if (body != null)
		{
			body.FarseerBody.OnCollision += OnCollision;
		}
		ItemContainer component2 = GetComponent<ItemContainer>();
		if (component2 != null)
		{
			ownInventory = component2.Inventory;
		}
		OwnInventories = (from ic in GetComponents<ItemContainer>()
			select ic.Inventory).ToImmutableArray();
		qualityComponent = GetComponent<Quality>();
		IsLadder = GetComponent<Ladder>() != null;
		IsSecondaryItem = IsLadder || (GetComponent<Controller>()?.IsSecondaryItem ?? false);
		if (callOnItemLoaded)
		{
			foreach (ItemComponent component4 in components)
			{
				component4.OnItemLoaded();
			}
		}
		IEnumerable<ItemComponent> source = components.Where((ItemComponent c) => c is Holdable);
		if (source.Count() > 1)
		{
			DebugConsole.AddWarning($"Item {Prefab.Identifier} has multiple {"Holdable"} components ({string.Join(", ", source.Select((ItemComponent h) => h.GetType().Name))}).", Prefab.ContentPackage);
		}
		InsertToList();
		ItemList.Add(this);
		if (Prefab.IsDangerous)
		{
			_dangerousItems.Add(this);
		}
		if (Repairables.Any())
		{
			_repairableItems.Add(this);
		}
		if (Prefab.SonarSize > 0f)
		{
			_sonarVisibleItems.Add(this);
		}
		if (Prefab.IsAITurretTarget)
		{
			_turretTargetItems.Add(this);
		}
		if (Prefab.Tags.Contains(Barotrauma.Tags.ChairItem))
		{
			_chairItems.Add(this);
		}
		CheckCleanable();
		DebugConsole.Log("Created " + Name + " (" + ID + ")");
		if (Components.Any((ItemComponent ic) => ic is Wire) && Components.All((ItemComponent ic) => ic is Wire || ic is Holdable))
		{
			isWire = true;
		}
		if (HasTag(Barotrauma.Tags.LogicItem))
		{
			isLogic = true;
		}
		ApplyStatusEffects(ActionType.OnSpawn, 1f);
		CampaignMode campaignMode = GameMain.GameSession?.Campaign;
		if (campaignMode != null)
		{
			if (HasTag(Barotrauma.Tags.OxygenSource))
			{
				conditionMultiplierCampaign *= campaignMode.Settings.OxygenMultiplier;
			}
			if (HasTag(Barotrauma.Tags.ReactorFuel))
			{
				conditionMultiplierCampaign *= campaignMode.Settings.FuelMultiplier;
			}
		}
		condition *= conditionMultiplierCampaign;
		RecalculateConditionValues();
		if (callOnItemLoaded)
		{
			FullyInitialized = true;
		}
		HasBeenInstantiatedOnce = true;
	}

	public bool IsContainerPreferred(ItemContainer container, out bool isPreferencesDefined, out bool isSecondary, bool requireConditionRestriction = false)
	{
		return Prefab.IsContainerPreferred(this, container, out isPreferencesDefined, out isSecondary, requireConditionRestriction);
	}

	public override MapEntity Clone()
	{
		Item item = new Item(rect, Prefab, base.Submarine, callOnItemLoaded: false, 0)
		{
			defaultRect = defaultRect
		};
		foreach (KeyValuePair<Identifier, SerializableProperty> serializableProperty in SerializableProperties)
		{
			if (!serializableProperty.Value.Attributes.OfType<Serialize>().None())
			{
				item.SerializableProperties[serializableProperty.Key].TrySetValue(item, serializableProperty.Value.GetValue(this));
			}
		}
		if (components.Count != item.components.Count)
		{
			string text = "Error while cloning item \"" + Name + "\" - clone does not have the same number of components. ";
			text = text + "Original components: " + string.Join(", ", components.Select((ItemComponent c) => c.GetType().ToString()));
			text = text + ", cloned components: " + string.Join(", ", item.components.Select((ItemComponent c) => c.GetType().ToString()));
			DebugConsole.ThrowError(text);
			GameAnalyticsManager.AddErrorEventOnce("Item.Clone:" + Name, GameAnalyticsManager.ErrorSeverity.Error, text);
		}
		for (int num = 0; num < components.Count && num < item.components.Count; num++)
		{
			foreach (KeyValuePair<Identifier, SerializableProperty> item3 in components[num].SerializableProperties.OrderBy((KeyValuePair<Identifier, SerializableProperty> s) => s.Key))
			{
				if (!item3.Value.Attributes.OfType<Serialize>().None())
				{
					item.components[num].SerializableProperties[item3.Key].TrySetValue(item.components[num], item3.Value.GetValue(components[num]));
				}
			}
			foreach (KeyValuePair<RelatedItem.RelationType, List<RelatedItem>> requiredItem in components[num].RequiredItems)
			{
				for (int num2 = 0; num2 < requiredItem.Value.Count; num2++)
				{
					if (item.components[num].RequiredItems.ContainsKey(requiredItem.Key) && item.components[num].RequiredItems[requiredItem.Key].Count > num2)
					{
						item.components[num].RequiredItems[requiredItem.Key][num2].JoinedIdentifiers = requiredItem.Value[num2].JoinedIdentifiers;
					}
				}
			}
		}
		if (base.FlippedX)
		{
			item.FlipX(relativeToSub: false);
		}
		if (base.FlippedY)
		{
			item.FlipY(relativeToSub: false);
		}
		item.Rotation = Rotation;
		foreach (ItemComponent component in item.components)
		{
			component.OnItemLoaded();
		}
		Dictionary<ushort, Item> dictionary = new Dictionary<ushort, Item>();
		for (int num3 = 0; num3 < components.Count && num3 < item.components.Count; num3++)
		{
			ItemComponent itemComponent = components[num3];
			ItemComponent itemComponent2 = item.components[num3];
			if (!(itemComponent is ItemContainer itemContainer) || !(itemComponent2 is ItemContainer itemContainer2))
			{
				continue;
			}
			foreach (Item allItem in itemContainer.Inventory.AllItems)
			{
				Item item2 = (Item)allItem.Clone();
				itemContainer2.Inventory.TryPutItem(item2, null);
				dictionary.Add(allItem.ID, item2);
			}
		}
		for (int num4 = 0; num4 < components.Count && num4 < item.components.Count; num4++)
		{
			ItemComponent itemComponent3 = components[num4];
			ItemComponent itemComponent4 = item.components[num4];
			if (itemComponent3.GetType() == itemComponent4.GetType())
			{
				itemComponent4.Clone(itemComponent3);
			}
			if (itemComponent3 is CircuitBox original && itemComponent4 is CircuitBox circuitBox)
			{
				circuitBox.CloneFrom(original, dictionary);
			}
		}
		item.FullyInitialized = true;
		return item;
	}

	public void AddComponent(ItemComponent component)
	{
		allPropertyObjects.Add(component);
		components.Add(component);
		if (component.IsActive || component.UpdateWhenInactive || component.Parent != null || (component.IsActiveConditionals != null && component.IsActiveConditionals.Any()))
		{
			updateableComponents.Add(component);
		}
		ItemComponent itemComponent = component;
		itemComponent.OnActiveStateChanged = (Action<bool>)Delegate.Combine(itemComponent.OnActiveStateChanged, (Action<bool>)delegate(bool isActive)
		{
			bool flag = false;
			if (!isActive && !component.UpdateWhenInactive && !flag && component.Parent == null && (component.IsActiveConditionals == null || !component.IsActiveConditionals.Any()))
			{
				if (updateableComponents.Contains(component))
				{
					updateableComponents.Remove(component);
				}
			}
			else if (!updateableComponents.Contains(component))
			{
				updateableComponents.Add(component);
				IsActive = true;
			}
		});
		Type type = component.GetType();
		CacheComponent(type);
		Type baseType = type.BaseType;
		while (baseType != null)
		{
			CacheComponent(baseType);
			baseType = baseType.BaseType;
		}
		void CacheComponent(Type t)
		{
			if (!componentsByType.TryGetValue(t, out var value))
			{
				value = new List<ItemComponent>();
				componentsByType.Add(t, value);
			}
			if (!value.Contains(component))
			{
				value.Add(component);
			}
		}
	}

	public void EnableDrawableComponent(IDrawableComponent drawable)
	{
		if (!drawableComponents.Contains(drawable))
		{
			drawableComponents.Add(drawable);
			hasComponentsToDraw = true;
		}
	}

	public void DisableDrawableComponent(IDrawableComponent drawable)
	{
		if (drawableComponents.Contains(drawable))
		{
			drawableComponents.Remove(drawable);
			hasComponentsToDraw = drawableComponents.Count > 0;
		}
	}

	public int GetComponentIndex(ItemComponent component)
	{
		return components.IndexOf(component);
	}

	public T GetComponent<T>() where T : ItemComponent
	{
		if (componentsByType.TryGetValue(typeof(T), out var value))
		{
			return (T)value.First();
		}
		return null;
	}

	public IEnumerable<T> GetComponents<T>()
	{
		if (typeof(T) == typeof(ItemComponent))
		{
			return components.Cast<T>();
		}
		if (componentsByType.TryGetValue(typeof(T), out var value))
		{
			return value.Cast<T>();
		}
		return Enumerable.Empty<T>();
	}

	public float GetQualityModifier(Quality.StatType statType)
	{
		return GetComponent<Quality>()?.GetValue(statType) ?? 0f;
	}

	public void RemoveContained(Item contained)
	{
		ownInventory?.RemoveItem(contained);
		contained.Container = null;
	}

	public void SetTransform(Vector2 simPosition, float rotation, bool findNewHull = true, bool setPrevTransform = true, Submarine forceSubmarine = null)
	{
		if (!MathUtils.IsValid(simPosition))
		{
			string[] obj = new string[6] { "Attempted to move the item ", Name, " to an invalid position (", null, null, null };
			Vector2 vector = simPosition;
			obj[3] = vector.ToString();
			obj[4] = ")\n";
			obj[5] = Environment.StackTrace.CleanupStackTrace();
			string text = string.Concat(obj);
			DebugConsole.ThrowError(text);
			GameAnalyticsManager.AddErrorEventOnce("Item.SetPosition:InvalidPosition" + ID, GameAnalyticsManager.ErrorSeverity.Error, text);
		}
		else
		{
			if (body != null)
			{
				body.SetTransformIgnoreContacts(simPosition, rotation, setPrevTransform);
			}
			Vector2 vector2 = ConvertUnits.ToDisplayUnits(simPosition);
			rect.X = (int)MathF.Round(vector2.X - (float)rect.Width / 2f);
			rect.Y = (int)MathF.Round(vector2.Y + (float)rect.Height / 2f);
			if (findNewHull)
			{
				FindHull();
			}
			if (forceSubmarine != null)
			{
				base.Submarine = forceSubmarine;
			}
		}
	}

	public bool AllowDroppingOnSwapWith(Item otherItem)
	{
		if (!Prefab.AllowDroppingOnSwap || otherItem == null)
		{
			return false;
		}
		if (Prefab.AllowDroppingOnSwapWith.Any())
		{
			foreach (Identifier item in Prefab.AllowDroppingOnSwapWith)
			{
				Identifier b = item;
				if (otherItem.Prefab.Identifier == b)
				{
					return true;
				}
				if (otherItem.HasTag(b))
				{
					return true;
				}
			}
			return false;
		}
		return true;
	}

	public void SetActiveSprite()
	{
	}

	public void CheckCleanable()
	{
		Pickable component = GetComponent<Pickable>();
		if (component != null && !component.IsAttached && Prefab.PreferredContainers.Any() && (container == null || container.HasTag(Barotrauma.Tags.AllowCleanup)))
		{
			if (!_cleanableItems.Contains(this))
			{
				_cleanableItems.Add(this);
			}
		}
		else
		{
			_cleanableItems.Remove(this);
		}
	}

	public override void Move(Vector2 amount, bool ignoreContacts = true)
	{
		if (!MathUtils.IsValid(amount))
		{
			DebugConsole.ThrowError($"Attempted to move an item by an invalid amount ({amount})\n{Environment.StackTrace.CleanupStackTrace()}");
			return;
		}
		base.Move(amount, ignoreContacts);
		if (ItemList != null && body != null)
		{
			if (ignoreContacts)
			{
				body.SetTransformIgnoreContacts(body.SimPosition + ConvertUnits.ToSimUnits(amount), body.Rotation);
			}
			else
			{
				body.SetTransform(body.SimPosition + ConvertUnits.ToSimUnits(amount), body.Rotation);
			}
		}
		foreach (ItemComponent component in components)
		{
			component.Move(amount, ignoreContacts);
		}
		if (body == null)
		{
			Screen selected = Screen.Selected;
			if (selected == null || !selected.IsEditor)
			{
				return;
			}
		}
		Submarine submarine = base.Submarine;
		if (submarine == null || !submarine.Loading)
		{
			FindHull();
		}
	}

	public Rectangle TransformTrigger(Rectangle trigger, bool world = false)
	{
		Rectangle rectangle = (world ? base.WorldRect : Rect);
		Rectangle result = new Rectangle((int)((float)rectangle.X + (float)trigger.X * Scale), (int)((float)rectangle.Y + (float)trigger.Y * Scale), (trigger.Width == 0) ? Rect.Width : ((int)((float)trigger.Width * Scale)), (trigger.Height == 0) ? Rect.Height : ((int)((float)trigger.Height * Scale)));
		if (base.FlippedX)
		{
			result.X = rectangle.X + (rectangle.Right - result.Right);
		}
		if (base.FlippedY)
		{
			result.Y = rectangle.Y + (rectangle.Y - rectangle.Height - (result.Y - result.Height));
		}
		return result;
	}

	public override Quad2D GetTransformedQuad()
	{
		return Quad2D.FromSubmarineRectangle(rect).Rotated(0f - RotationRad);
	}

	public static void UpdateHulls()
	{
		foreach (Item item in ItemList)
		{
			item.FindHull();
		}
	}

	public Hull FindHull()
	{
		if (parentInventory != null && parentInventory.Owner != null)
		{
			if (parentInventory.Owner is Character character)
			{
				CurrentHull = character.AnimController.CurrentHull;
			}
			else if (parentInventory.Owner is Item item)
			{
				CurrentHull = item.CurrentHull;
			}
			base.Submarine = parentInventory.Owner.Submarine;
			if (body != null)
			{
				body.Submarine = base.Submarine;
			}
			return CurrentHull;
		}
		CurrentHull = Hull.FindHull(WorldPosition, CurrentHull);
		if (body != null && body.Enabled && (body.BodyType == BodyType.Dynamic || base.Submarine == null))
		{
			base.Submarine = CurrentHull?.Submarine;
			body.Submarine = base.Submarine;
		}
		return CurrentHull;
	}

	private void RefreshRootContainer()
	{
		Item item = null;
		inWaterProofContainer = false;
		if (Container != null)
		{
			Item item2 = Container;
			inWaterProofContainer |= Container.WaterProof;
			while (item2.Container != null)
			{
				item2 = item2.Container;
				if (item2 == this)
				{
					DebugConsole.ThrowError($"Invalid container hierarchy: \"{Prefab.Identifier}\" was contained inside itself!\n{Environment.StackTrace.CleanupStackTrace()}");
					item2 = null;
					break;
				}
				inWaterProofContainer |= item2.WaterProof;
			}
			item = item2;
		}
		if (item == RootContainer)
		{
			return;
		}
		RootContainer = item;
		IsActive = true;
		foreach (Item containedItem in ContainedItems)
		{
			containedItem.RefreshRootContainer();
		}
	}

	private void RefreshInWaterProofContainer()
	{
		inWaterProofContainer = false;
		if (container == null)
		{
			return;
		}
		if (container.WaterProof || container.inWaterProofContainer)
		{
			inWaterProofContainer = true;
		}
		foreach (Item containedItem in ContainedItems)
		{
			containedItem.RefreshInWaterProofContainer();
		}
	}

	public bool HasAccess(Character character)
	{
		if (character.IsBot && IgnoreByAI(character))
		{
			return false;
		}
		if (!IsInteractable(character))
		{
			return false;
		}
		ItemContainer component = GetComponent<ItemContainer>();
		if (component != null && !component.HasAccess(character))
		{
			return false;
		}
		if (Container != null && !Container.HasAccess(character))
		{
			return false;
		}
		Pickable component2 = GetComponent<Pickable>();
		if (component2 != null && !component2.CanBePicked)
		{
			return false;
		}
		return true;
	}

	public bool IsOwnedBy(Entity entity)
	{
		return FindParentInventory((Inventory i) => i.Owner == entity) != null;
	}

	public Entity GetRootInventoryOwner()
	{
		if (ParentInventory == null)
		{
			return this;
		}
		if (ParentInventory.Owner is Character)
		{
			return ParentInventory.Owner;
		}
		if (RootContainer?.ParentInventory?.Owner is Character)
		{
			return RootContainer.ParentInventory.Owner;
		}
		return RootContainer ?? this;
	}

	public Inventory FindParentInventory(Func<Inventory, bool> predicate)
	{
		if (parentInventory != null)
		{
			if (predicate(parentInventory))
			{
				return parentInventory;
			}
			if (parentInventory.Owner is Item item)
			{
				return item.FindParentInventory(predicate);
			}
		}
		return null;
	}

	public void SetContainedItemPositions()
	{
		ImmutableArray<ItemInventory>.Enumerator enumerator = OwnInventories.GetEnumerator();
		while (enumerator.MoveNext())
		{
			ItemInventory current = enumerator.Current;
			current.Container.SetContainedItemPositions();
		}
	}

	public void AddTag(string tag)
	{
		AddTag(tag.ToIdentifier());
	}

	public void AddTag(Identifier tag)
	{
		tags.Add(tag);
	}

	public void RemoveTag(Identifier tag)
	{
		if (tags.Contains(tag))
		{
			tags.Remove(tag);
		}
	}

	public bool HasTag(Identifier tag)
	{
		if (!tags.Contains(tag))
		{
			return base.Prefab.Tags.Contains(tag);
		}
		return true;
	}

	public bool HasIdentifierOrTags(IEnumerable<Identifier> identifiersOrTags)
	{
		if (identifiersOrTags.Contains(Prefab.Identifier))
		{
			return true;
		}
		return HasTag(identifiersOrTags);
	}

	public void ReplaceTag(string tag, string newTag)
	{
		ReplaceTag(tag.ToIdentifier(), newTag.ToIdentifier());
	}

	public void ReplaceTag(Identifier tag, Identifier newTag)
	{
		if (tags.Contains(tag))
		{
			tags.Remove(tag);
			tags.Add(newTag);
		}
	}

	public IReadOnlyCollection<Identifier> GetTags()
	{
		return tags;
	}

	public bool HasTag(IEnumerable<Identifier> allowedTags)
	{
		foreach (Identifier allowedTag in allowedTags)
		{
			if (HasTag(allowedTag))
			{
				return true;
			}
		}
		return false;
	}

	public bool ConditionalMatches(PropertyConditional conditional)
	{
		return ConditionalMatches(conditional, checkContainer: true);
	}

	public bool ConditionalMatches(PropertyConditional conditional, bool checkContainer)
	{
		if (checkContainer && conditional.TargetContainer)
		{
			if (conditional.TargetGrandParent)
			{
				if (container?.container != null)
				{
					return container.container.ConditionalMatches(conditional, checkContainer: false);
				}
				return false;
			}
			if (container != null)
			{
				return container.ConditionalMatches(conditional, checkContainer: false);
			}
			return false;
		}
		if (string.IsNullOrEmpty(conditional.TargetItemComponent))
		{
			return conditional.Matches(this);
		}
		switch (conditional.ItemComponentComparison)
		{
		case PropertyConditional.LogicalOperatorType.Or:
			foreach (ItemComponent component in components)
			{
				if (MatchesComponent(component, conditional) && conditional.Matches(component))
				{
					return true;
				}
			}
			return false;
		case PropertyConditional.LogicalOperatorType.And:
		{
			bool result = false;
			{
				foreach (ItemComponent component2 in components)
				{
					if (MatchesComponent(component2, conditional))
					{
						result = true;
						if (!conditional.Matches(component2))
						{
							return false;
						}
					}
				}
				return result;
			}
		}
		default:
			throw new NotSupportedException();
		}
		static bool MatchesComponent(ItemComponent comp, PropertyConditional cond)
		{
			return comp.Name == cond.TargetItemComponent;
		}
	}

	public IEnumerable<StatusEffect> GetStatusEffectsOfType(ActionType type)
	{
		if (!hasStatusEffectsOfType[(int)type])
		{
			return Enumerable.Empty<StatusEffect>();
		}
		return statusEffectLists[type];
	}

	public void ApplyStatusEffects(ActionType type, float deltaTime, Character character = null, Limb limb = null, Entity useTarget = null, bool isNetworkEvent = false, Vector2? worldPosition = null)
	{
		if (!hasStatusEffectsOfType[(int)type])
		{
			return;
		}
		foreach (StatusEffect item in statusEffectLists[type])
		{
			ApplyStatusEffect(item, type, deltaTime, character, limb, useTarget, isNetworkEvent, checkCondition: false, worldPosition);
		}
	}

	public void ApplyStatusEffect(StatusEffect effect, ActionType type, float deltaTime, Character character = null, Limb limb = null, Entity useTarget = null, bool isNetworkEvent = false, bool checkCondition = true, Vector2? worldPosition = null)
	{
		if (effect.ShouldWaitForInterval(this, deltaTime) || (!isNetworkEvent && checkCondition && condition == 0f && !effect.AllowWhenBroken && effect.type != ActionType.OnBroken) || effect.type != type)
		{
			return;
		}
		bool flag = effect.TargetIdentifiers == null;
		targets.Clear();
		if (effect.HasTargetType(StatusEffect.TargetType.Contained))
		{
			foreach (Item containedItem in ContainedItems)
			{
				if ((effect.TargetIdentifiers == null || effect.TargetIdentifiers.Contains(((MapEntity)containedItem).Prefab.Identifier) || effect.TargetIdentifiers.Any((Identifier id) => containedItem.HasTag(id))) && (effect.TargetSlot <= -1 || OwnInventory.GetItemsAt(effect.TargetSlot).Contains(containedItem)))
				{
					flag = true;
					targets.AddRange(containedItem.AllPropertyObjects);
				}
			}
		}
		if (effect.HasTargetType(StatusEffect.TargetType.NearbyCharacters) || effect.HasTargetType(StatusEffect.TargetType.NearbyItems))
		{
			effect.AddNearbyTargets(WorldPosition, targets);
			if (targets.Count > 0)
			{
				flag = true;
			}
		}
		if (effect.HasTargetType(StatusEffect.TargetType.UseTarget) && useTarget is ISerializableEntity item)
		{
			flag = true;
			targets.Add(item);
		}
		if (effect.HasTargetType(StatusEffect.TargetType.LinkedEntities))
		{
			foreach (MapEntity item4 in linkedTo)
			{
				if (item4 is Item item2)
				{
					targets.AddRange(item2.AllPropertyObjects);
				}
				else if (item4 is ISerializableEntity item3)
				{
					targets.Add(item3);
				}
			}
		}
		if (!flag)
		{
			return;
		}
		if (effect.HasTargetType(StatusEffect.TargetType.Hull) && CurrentHull != null)
		{
			targets.Add(CurrentHull);
		}
		if (effect.HasTargetType(StatusEffect.TargetType.This))
		{
			foreach (ISerializableEntity allPropertyObject in AllPropertyObjects)
			{
				targets.Add(allPropertyObject);
			}
		}
		if (character != null)
		{
			if (effect.HasTargetType(StatusEffect.TargetType.Character))
			{
				if (type == ActionType.OnContained && ParentInventory is CharacterInventory characterInventory)
				{
					targets.Add(characterInventory.Owner as ISerializableEntity);
				}
				else
				{
					targets.Add(character);
				}
			}
			if (effect.HasTargetType(StatusEffect.TargetType.AllLimbs))
			{
				targets.AddRange(character.AnimController.Limbs);
			}
			if (effect.HasTargetType(StatusEffect.TargetType.Limb) && limb == null && effect.targetLimbs != null)
			{
				Limb[] limbs = character.AnimController.Limbs;
				foreach (Limb limb2 in limbs)
				{
					if (effect.targetLimbs.Contains(limb2.type))
					{
						targets.Add(limb2);
					}
				}
			}
		}
		if (effect.HasTargetType(StatusEffect.TargetType.Limb) && limb != null)
		{
			targets.Add(limb);
		}
		if (Container != null && effect.HasTargetType(StatusEffect.TargetType.Parent))
		{
			targets.AddRange(Container.AllPropertyObjects);
		}
		effect.Apply(type, deltaTime, this, targets, worldPosition);
	}

	public AttackResult AddDamage(Character attacker, Vector2 worldPosition, Attack attack, Vector2 impulseDirection, float deltaTime, bool playSound = true)
	{
		if (Indestructible || InvulnerableToDamage)
		{
			return default(AttackResult);
		}
		float itemDamage = attack.GetItemDamage(deltaTime, Prefab.ItemDamageMultiplier);
		Condition -= itemDamage;
		if (itemDamage >= Prefab.OnDamagedThreshold)
		{
			ApplyStatusEffects(ActionType.OnDamaged, 1f);
		}
		return new AttackResult(itemDamage);
	}

	private void SetCondition(float value, bool isNetworkEvent, bool executeEffects = true)
	{
		if ((!isNetworkEvent && GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) || !MathUtils.IsValid(value) || Indestructible || (InvulnerableToDamage && value <= condition))
		{
			return;
		}
		bool isFullCondition = IsFullCondition;
		float num = value - condition;
		Door component = GetComponent<Door>();
		if (component != null && component.IsStuck && num < 0f)
		{
			float num2 = 0f - num;
			float stuck = component.Stuck;
			component.Stuck -= num2;
			if (component.IsStuck)
			{
				return;
			}
			float num3 = num2 - stuck;
			if (num3 < 0f)
			{
				return;
			}
			value -= num3;
		}
		condition = MathHelper.Clamp(value, 0f, MaxCondition);
		if (MathUtils.NearlyEqual(prevCondition, value, 1E-06f))
		{
			return;
		}
		RecalculateConditionValues();
		bool wasPreviousConditionChanged = false;
		if (condition == 0f && prevCondition > 0f)
		{
			flagChangedConnections(connections);
			SetPreviousCondition();
			if (executeEffects)
			{
				ApplyStatusEffects(ActionType.OnBroken, 1f);
			}
		}
		else if (condition > 0f && prevCondition <= 0f)
		{
			flagChangedConnections(connections);
		}
		SetActiveSprite();
		if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer)
		{
			bool flag = false;
			if (!MathUtils.NearlyEqual(lastSentCondition, condition) && (condition <= 0f || condition >= MaxCondition))
			{
				sendConditionUpdateTimer = 0f;
				flag = true;
			}
			else if (Math.Abs(lastSentCondition - condition) > 1f || isFullCondition != IsFullCondition)
			{
				flag = true;
			}
			if (flag && !itemsWithPendingConditionUpdates.Contains(this))
			{
				itemsWithPendingConditionUpdates.Add(this);
			}
		}
		if (!wasPreviousConditionChanged)
		{
			SetPreviousCondition();
		}
		void SetPreviousCondition()
		{
			LastConditionChange = condition - prevCondition;
			ConditionLastUpdated = Timing.TotalTime;
			prevCondition = condition;
			wasPreviousConditionChanged = true;
		}
		static void flagChangedConnections(Dictionary<string, Connection> connections)
		{
			if (connections == null)
			{
				return;
			}
			foreach (Connection value2 in connections.Values)
			{
				if (value2.IsPower)
				{
					Powered.ChangedConnections.Add(value2);
					foreach (Connection recipient in value2.Recipients)
					{
						Powered.ChangedConnections.Add(recipient);
					}
				}
			}
		}
	}

	public void RecalculateConditionValues()
	{
		MaxCondition = Prefab.Health * healthMultiplier * conditionMultiplierCampaign * maxRepairConditionMultiplier * (1f + GetQualityModifier(Barotrauma.Items.Components.Quality.StatType.Condition));
		IsFullCondition = MathUtils.NearlyEqual(Condition, MaxCondition);
		ConditionPercentage = MathUtils.Percentage(Condition, MaxCondition);
	}

	private bool IsInWater()
	{
		if (CurrentHull == null)
		{
			return true;
		}
		float surface = CurrentHull.Surface;
		if (CurrentHull.WaterVolume > 0f)
		{
			return Position.Y < surface;
		}
		return false;
	}

	public void SendPendingNetworkUpdates()
	{
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember != null && networkMember.IsServer && itemsWithPendingConditionUpdates.Contains(this))
		{
			SendPendingNetworkUpdatesInternal();
			itemsWithPendingConditionUpdates.Remove(this);
		}
	}

	private void SendPendingNetworkUpdatesInternal()
	{
		CreateStatusEvent(loadingRound: false);
		lastSentCondition = condition;
		sendConditionUpdateTimer = 0.15f;
	}

	public void CreateStatusEvent(bool loadingRound)
	{
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember != null && networkMember.IsServer && condition <= 0f && StatusEffect.DurationList.Any((DurationListElement d) => d.Targets.Contains(this) && d.Parent.HasTag(Barotrauma.Tags.OnFireStatusEffectTag)))
		{
			GameMain.NetworkMember.CreateEntityEvent(this, new ApplyStatusEffectEventData(ActionType.OnFire));
		}
		GameMain.NetworkMember.CreateEntityEvent(this, new ItemStatusEventData(loadingRound));
	}

	public static void UpdatePendingConditionUpdates(float deltaTime)
	{
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember == null || !networkMember.IsServer)
		{
			return;
		}
		for (int i = 0; i < itemsWithPendingConditionUpdates.Count; i++)
		{
			Item item = itemsWithPendingConditionUpdates[i];
			if (item == null || item.Removed)
			{
				itemsWithPendingConditionUpdates.RemoveAt(i--);
				continue;
			}
			Submarine submarine = item.Submarine;
			if (submarine == null || !submarine.Loading)
			{
				item.sendConditionUpdateTimer -= deltaTime;
				if (item.sendConditionUpdateTimer <= 0f)
				{
					item.SendPendingNetworkUpdatesInternal();
					itemsWithPendingConditionUpdates.RemoveAt(i--);
				}
			}
		}
	}

	public override void Update(float deltaTime, Camera cam)
	{
		if (!IsActive || base.IsLayerHidden || IsInRemoveQueue)
		{
			return;
		}
		if (impactQueue != null)
		{
			float result;
			while (impactQueue.TryDequeue(out result))
			{
				ReceiveImpact(result);
			}
		}
		if (isDroppedStackOwner && body != null)
		{
			foreach (Item item in droppedStack)
			{
				if (item != this)
				{
					item.body.Enabled = false;
					item.body.SetTransformIgnoreContacts(SimPosition, body.Rotation);
				}
			}
		}
		if (aiTarget != null && aiTarget.NeedsUpdate)
		{
			aiTarget.Update(deltaTime);
		}
		ActionType actionType = ((parentInventory == null) ? ActionType.OnNotContained : ActionType.OnContained);
		ApplyStatusEffects(ActionType.Always, deltaTime, (parentInventory as CharacterInventory)?.Owner as Character);
		ApplyStatusEffects(actionType, deltaTime, (parentInventory as CharacterInventory)?.Owner as Character);
		for (int i = 0; i < updateableComponents.Count; i++)
		{
			ItemComponent itemComponent = updateableComponents[i];
			int num;
			if (itemComponent.InheritParentIsActive)
			{
				ItemComponent parent = itemComponent.Parent;
				num = ((parent != null && !parent.IsActive) ? 1 : 0);
			}
			else
			{
				num = 0;
			}
			bool flag = (byte)num != 0;
			if (itemComponent.IsActiveConditionals != null && !flag)
			{
				if (itemComponent.IsActiveConditionalComparison == PropertyConditional.LogicalOperatorType.And)
				{
					bool isActive = true;
					foreach (PropertyConditional isActiveConditional in itemComponent.IsActiveConditionals)
					{
						if (!ConditionalMatches(isActiveConditional))
						{
							isActive = false;
							break;
						}
					}
					itemComponent.IsActive = isActive;
				}
				else
				{
					bool isActive2 = false;
					foreach (PropertyConditional isActiveConditional2 in itemComponent.IsActiveConditionals)
					{
						if (ConditionalMatches(isActiveConditional2))
						{
							isActive2 = true;
							break;
						}
					}
					itemComponent.IsActive = isActive2;
				}
			}
			itemComponent.WasUsed = false;
			itemComponent.WasSecondaryUsed = false;
			if (itemComponent.IsActive || itemComponent.UpdateWhenInactive)
			{
				if (!itemComponent.UpdateWhenBroken && condition <= 0f)
				{
					itemComponent.UpdateBroken(deltaTime, cam);
				}
				else
				{
					itemComponent.Update(deltaTime, cam);
				}
			}
		}
		if (base.Removed)
		{
			return;
		}
		bool flag2 = hasInWaterStatusEffects || hasNotInWaterStatusEffects;
		if (body != null && body.Enabled)
		{
			if (Math.Abs(body.LinearVelocity.X) > 0.01f || Math.Abs(body.LinearVelocity.Y) > 0.01f || transformDirty)
			{
				if (body.CollisionCategories != Category.None)
				{
					UpdateTransform();
				}
				if (CurrentHull == null && Level.Loaded != null && body.SimPosition.Y < ConvertUnits.ToSimUnits(-1000000))
				{
					Entity.Spawner?.AddItemToRemoveQueue(this);
					return;
				}
			}
			flag2 = true;
			UpdateNetPosition(deltaTime);
			if (inWater)
			{
				ApplyWaterForces();
				CurrentHull?.ApplyFlowForces(deltaTime, this);
			}
		}
		if (flag2)
		{
			bool flag3 = inWater;
			inWater = !inWaterProofContainer && IsInWater();
			if (inWater && !flag3 && CurrentHull != null && body != null && body.LinearVelocity.Y < -1f)
			{
				Projectile component = GetComponent<Projectile>();
				if (component == null || !component.IsActive)
				{
					body.LinearVelocity *= 0.2f;
				}
			}
			if ((hasInWaterStatusEffects || hasNotInWaterStatusEffects) && condition > 0f)
			{
				ApplyStatusEffects(inWater ? ActionType.InWater : ActionType.NotInWater, deltaTime);
			}
			if (inWaterProofContainer && !hasNotInWaterStatusEffects)
			{
				flag2 = false;
			}
		}
		if (!flag2 && updateableComponents.Count == 0 && (aiTarget == null || !aiTarget.NeedsUpdate) && !hasStatusEffectsOfType[0] && !hasStatusEffectsOfType[(int)actionType] && (body == null || !body.Enabled))
		{
			IsActive = false;
		}
	}

	public void UpdateTransform()
	{
		if (body == null)
		{
			return;
		}
		Submarine submarine = base.Submarine;
		Projectile component = GetComponent<Projectile>();
		if (component?.StickTarget != null)
		{
			if (component?.StickTarget.UserData is Limb { character: not null } limb)
			{
				base.Submarine = (body.Submarine = limb.character.Submarine);
				currentHull = limb.character.CurrentHull;
			}
			else if (component.StickTarget.UserData is Structure structure)
			{
				base.Submarine = (body.Submarine = structure.Submarine);
				currentHull = Hull.FindHull(WorldPosition, CurrentHull);
			}
			else if (component.StickTarget.UserData is Item item)
			{
				base.Submarine = (body.Submarine = item.Submarine);
				currentHull = item.CurrentHull;
			}
			else if (component.StickTarget.UserData is Submarine)
			{
				base.Submarine = (body.Submarine = null);
				currentHull = null;
			}
		}
		else
		{
			FindHull();
		}
		if (base.Submarine == null && submarine != null)
		{
			body.SetTransformIgnoreContacts(body.SimPosition + submarine.SimPosition, body.Rotation);
		}
		else if (base.Submarine != null && submarine == null)
		{
			body.SetTransformIgnoreContacts(body.SimPosition - base.Submarine.SimPosition, body.Rotation);
		}
		else if (base.Submarine != null && submarine != null && base.Submarine != submarine)
		{
			body.SetTransformIgnoreContacts(body.SimPosition + submarine.SimPosition - base.Submarine.SimPosition, body.Rotation);
		}
		if (base.Submarine != submarine)
		{
			foreach (Item containedItem in ContainedItems)
			{
				if (containedItem != null)
				{
					containedItem.Submarine = base.Submarine;
				}
			}
		}
		Vector2 vector = ConvertUnits.ToDisplayUnits(body.SimPosition);
		rect.X = (int)(vector.X - (float)rect.Width / 2f);
		rect.Y = (int)(vector.Y + (float)rect.Height / 2f);
		if (Math.Abs(body.LinearVelocity.X) > 64f || Math.Abs(body.LinearVelocity.Y) > 64f)
		{
			body.LinearVelocity = new Vector2(MathHelper.Clamp(body.LinearVelocity.X, -64f, 64f), MathHelper.Clamp(body.LinearVelocity.Y, -64f, 64f));
		}
		transformDirty = false;
	}

	private void ApplyWaterForces()
	{
		if (body.Mass <= 0f || body.Density <= 0f || body.BodyType != BodyType.Dynamic)
		{
			return;
		}
		float num = 1f;
		if (CurrentHull != null)
		{
			float num2 = CurrentHull.Rect.Y - CurrentHull.Rect.Height;
			float num3 = num2 + CurrentHull.WaterVolume / (float)CurrentHull.Rect.Width;
			num = Math.Min((num3 - Position.Y) / (float)rect.Height, 1f);
			if (num <= 0f)
			{
				return;
			}
		}
		bool flag = body.LinearVelocity.LengthSquared() > 0.001f;
		float num4 = body.Mass / body.Density;
		if (flag)
		{
			Vector2 localFront = body.GetLocalFront();
			Vector2 linearVelocityFromLocalPoint = body.FarseerBody.GetLinearVelocityFromLocalPoint(localFront);
			float num5 = linearVelocityFromLocalPoint.Length();
			float num6 = num5 * num5 * WaterDragCoefficient * num4 * 10f;
			if (body.FarseerBody.IsBullet)
			{
				num6 *= 0.1f;
			}
			Vector2 force = -linearVelocityFromLocalPoint / num5 * num6;
			Vector2 worldPoint = body.FarseerBody.GetWorldPoint(-localFront * 0.01f);
			body.ApplyForce(force, worldPoint);
		}
		if (flag || body.Density <= 10f)
		{
			Vector2 force2 = -GameMain.World.Gravity * body.FarseerBody.GravityScale * num * num4 * 10f;
			body.ApplyForce(force2);
		}
		if (Math.Abs(body.AngularVelocity) > 0.0001f)
		{
			body.ApplyTorque(body.AngularVelocity * num4 * -0.1f);
		}
	}

	private bool OnCollision(Fixture f1, Fixture f2, Contact contact)
	{
		if (transformDirty)
		{
			return false;
		}
		Projectile component = GetComponent<Projectile>();
		if (component != null)
		{
			if (f2.CollisionCategories == Category.Cat2)
			{
				return false;
			}
			if (component.IgnoredBodies != null && component.IgnoredBodies.Contains(f2.Body))
			{
				return false;
			}
			if (component.ShouldIgnoreSubmarineCollision(f2, contact))
			{
				return false;
			}
		}
		if (GameMain.GameSession == null || GameMain.GameSession.RoundDuration > 1f)
		{
			contact.GetWorldManifold(out var normal, out var _);
			if (contact.FixtureA.Body == f1.Body)
			{
				normal = -normal;
			}
			float item = Vector2.Dot(f1.Body.LinearVelocity, -normal);
			if (impactQueue == null)
			{
				impactQueue = new ConcurrentQueue<float>();
			}
			impactQueue.Enqueue(item);
		}
		IsActive = true;
		return true;
	}

	public void ReceiveImpact(float impactStrength, bool recursive = true)
	{
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember != null && networkMember.IsClient)
		{
			return;
		}
		if (ImpactTolerance > 0f && Math.Abs(impactStrength) > ImpactTolerance && Rand.Range(0f, 1f) < ImpactDamageProbability)
		{
			if (ImpactDamage != 0f)
			{
				Condition -= impactStrength * ImpactDamage;
			}
			if (hasStatusEffectsOfType[14])
			{
				foreach (StatusEffect item in statusEffectLists[ActionType.OnImpact])
				{
					ApplyStatusEffect(item, ActionType.OnImpact, 1f);
				}
				GameMain.Server?.CreateEntityEvent(this, new ApplyStatusEffectEventData(ActionType.OnImpact));
			}
		}
		if (!recursive)
		{
			return;
		}
		foreach (Item containedItem in ContainedItems)
		{
			if (containedItem.body != null)
			{
				containedItem.ReceiveImpact(impactStrength);
			}
		}
	}

	public override void FlipX(bool relativeToSub, bool force = false)
	{
		base.FlipX(relativeToSub);
		if (!Prefab.CanFlipX && !force)
		{
			base.FlippedX = false;
			return;
		}
		if (Prefab.AllowRotatingInEditor)
		{
			RotationRad = MathUtils.WrapAnglePi(0f - RotationRad);
		}
		foreach (ItemComponent component in components)
		{
			component.FlipX(relativeToSub);
		}
		SetContainedItemPositions();
	}

	public override void FlipY(bool relativeToSub, bool force = false)
	{
		base.FlipY(relativeToSub);
		if (!Prefab.CanFlipY && !force)
		{
			base.FlippedY = false;
			return;
		}
		if (Prefab.AllowRotatingInEditor)
		{
			RotationRad = MathUtils.WrapAngleTwoPi(0f - RotationRad);
		}
		foreach (ItemComponent component in components)
		{
			component.FlipY(relativeToSub);
		}
		SetContainedItemPositions();
	}

	public T GetDirectlyConnectedComponent<T>(Func<Connection, bool> connectionFilter = null) where T : ItemComponent
	{
		ConnectionPanel component = GetComponent<ConnectionPanel>();
		if (component == null)
		{
			return null;
		}
		foreach (Connection connection in component.Connections)
		{
			if (connectionFilter != null && !connectionFilter(connection))
			{
				continue;
			}
			foreach (Connection recipient in connection.Recipients)
			{
				T component2 = recipient.Item.GetComponent<T>();
				if (component2 != null)
				{
					return component2;
				}
			}
		}
		return null;
	}

	public List<T> GetConnectedComponents<T>(bool recursive = false, bool allowTraversingBackwards = true, Func<Connection, bool> connectionFilter = null) where T : ItemComponent
	{
		List<T> list = new List<T>();
		if (recursive)
		{
			HashSet<Connection> alreadySearched = new HashSet<Connection>();
			GetConnectedComponentsRecursive(alreadySearched, list, ignoreInactiveRelays: false, allowTraversingBackwards);
			return list;
		}
		ConnectionPanel component = GetComponent<ConnectionPanel>();
		if (component == null)
		{
			return list;
		}
		foreach (Connection connection in component.Connections)
		{
			if (connectionFilter != null && !connectionFilter(connection))
			{
				continue;
			}
			foreach (Connection recipient in connection.Recipients)
			{
				T component2 = recipient.Item.GetComponent<T>();
				if (component2 != null && !list.Contains(component2))
				{
					list.Add(component2);
				}
			}
		}
		return list;
	}

	private void GetConnectedComponentsRecursive<T>(HashSet<Connection> alreadySearched, List<T> connectedComponents, bool ignoreInactiveRelays = false, bool allowTraversingBackwards = true) where T : ItemComponent
	{
		ConnectionPanel component = GetComponent<ConnectionPanel>();
		if (component == null)
		{
			return;
		}
		foreach (Connection connection in component.Connections)
		{
			if (alreadySearched.Add(connection))
			{
				GetConnectedComponentsRecursive(connection, alreadySearched, connectedComponents, ignoreInactiveRelays, allowTraversingBackwards);
			}
		}
	}

	public List<T> GetConnectedComponentsRecursive<T>(Connection c, bool ignoreInactiveRelays = false, bool allowTraversingBackwards = true) where T : ItemComponent
	{
		List<T> list = new List<T>();
		HashSet<Connection> alreadySearched = new HashSet<Connection>();
		GetConnectedComponentsRecursive(c, alreadySearched, list, ignoreInactiveRelays, allowTraversingBackwards);
		return list;
	}

	private void GetConnectedComponentsRecursive<T>(Connection c, HashSet<Connection> alreadySearched, List<T> connectedComponents, bool ignoreInactiveRelays, bool allowTraversingBackwards = true) where T : ItemComponent
	{
		alreadySearched.Add(c);
		foreach (Connection item in GetRecipients(c))
		{
			if (alreadySearched.Contains(item))
			{
				continue;
			}
			T component = item.Item.GetComponent<T>();
			if (component != null && !connectedComponents.Contains(component))
			{
				connectedComponents.Add(component);
			}
			CircuitBox component2 = item.Item.GetComponent<CircuitBox>();
			if (component2 != null && component2.FindInputOutputConnection(item).TryUnwrap(out CircuitBoxConnection outValue))
			{
				if (outValue is CircuitBoxInputConnection circuitBoxInputConnection)
				{
					foreach (CircuitBoxConnection item2 in circuitBoxInputConnection.ExternallyConnectedTo)
					{
						if (!alreadySearched.Contains(item2.Connection))
						{
							CheckRecipient(item2.Connection);
						}
					}
				}
				else
				{
					foreach (CircuitBoxConnection item3 in outValue.ExternallyConnectedFrom)
					{
						if (!alreadySearched.Contains(item3.Connection) && allowTraversingBackwards)
						{
							CheckRecipient(item3.Connection);
						}
					}
				}
			}
			CheckRecipient(item);
		}
		if (ignoreInactiveRelays)
		{
			RelayComponent component3 = GetComponent<RelayComponent>();
			if (component3 != null && !component3.IsOn)
			{
				return;
			}
		}
		ImmutableArray<(Identifier, Identifier)>.Enumerator enumerator4 = connectionPairs.GetEnumerator();
		while (enumerator4.MoveNext())
		{
			var (identifier, identifier2) = enumerator4.Current;
			searchFromAToB(identifier, identifier2);
			if (allowTraversingBackwards)
			{
				searchFromAToB(identifier2, identifier);
			}
		}
		void CheckRecipient(Connection recipient)
		{
			WifiComponent component4 = recipient.Item.GetComponent<WifiComponent>();
			if (component4 != null && component4.CanTransmit())
			{
				foreach (WifiComponent item4 in component4.GetTransmittersInRange())
				{
					List<Connection> list = item4.Item.Connections;
					if (list != null)
					{
						foreach (Connection item5 in list)
						{
							if (item5.IsOutput != recipient.IsOutput && !alreadySearched.Contains(item5))
							{
								GetConnectedComponentsRecursive(item5, alreadySearched, connectedComponents, ignoreInactiveRelays, allowTraversingBackwards);
							}
						}
					}
				}
			}
			recipient.Item.GetConnectedComponentsRecursive(recipient, alreadySearched, connectedComponents, ignoreInactiveRelays, allowTraversingBackwards);
		}
		static IEnumerable<Connection> GetRecipients(Connection connection)
		{
			foreach (Connection recipient in connection.Recipients)
			{
				yield return recipient;
			}
			foreach (CircuitBoxConnection circuitBoxConnection in connection.CircuitBoxConnections)
			{
				yield return circuitBoxConnection.Connection;
			}
		}
		void searchFromAToB(Identifier connectionEndA, Identifier connectionEndB)
		{
			if (connectionEndA == c.Name)
			{
				Connection connection = c.Item.Connections.FirstOrDefault((Connection connection2) => connection2.Name == connectionEndB);
				if (connection != null && !alreadySearched.Contains(connection))
				{
					GetConnectedComponentsRecursive(connection, alreadySearched, connectedComponents, ignoreInactiveRelays, allowTraversingBackwards);
				}
			}
		}
	}

	public Controller FindController(ImmutableArray<Identifier>? tags = null)
	{
		List<Controller> connectedComponents = GetConnectedComponents<Controller>();
		bool flag = tags != null && tags.Value.Length > 0;
		if (connectedComponents.None() || (flag && connectedComponents.None((Controller c) => c.Item.HasTag(tags))))
		{
			connectedComponents = GetConnectedComponents<Controller>(recursive: true);
		}
		if (flag)
		{
			connectedComponents.RemoveAll((Controller c) => !c.Item.HasTag(tags));
		}
		Controller? controller;
		if (connectedComponents.Count >= 2)
		{
			controller = connectedComponents.FirstOrDefault((Controller c) => c.GetFocusTarget() == this);
			if (controller == null)
			{
				return connectedComponents.FirstOrDefault();
			}
		}
		else
		{
			controller = connectedComponents.FirstOrDefault();
		}
		return controller;
	}

	public bool TryFindController(out Controller controller, ImmutableArray<Identifier>? tags = null)
	{
		controller = FindController(tags);
		return controller != null;
	}

	public void SendSignal(string signal, string connectionName)
	{
		SendSignal(new Signal(signal), connectionName);
	}

	public void SendSignal(Signal signal, string connectionName)
	{
		if (connections != null && connections.TryGetValue(connectionName, out var value))
		{
			ref Item source = ref signal.source;
			if (source == null)
			{
				source = this;
			}
			SendSignal(signal, value);
		}
	}

	public void SendSignal(Signal signal, Connection connection)
	{
		LastSentSignalRecipients.Clear();
		if (connections == null || connection == null)
		{
			return;
		}
		signal.stepsTaken++;
		if (signal.stepsTaken > 5 && signal.source != null)
		{
			int num = 0;
			foreach (Connection lastSentSignalRecipient in signal.source.LastSentSignalRecipients)
			{
				if (lastSentSignalRecipient == connection)
				{
					num++;
					if (num > 2)
					{
						return;
					}
				}
			}
		}
		if (signal.stepsTaken > 10)
		{
			signal.stepsTaken = 0;
			bool flag = false;
			foreach (var delayedSignal in delayedSignals)
			{
				if (delayedSignal.Connection == connection && delayedSignal.Signal.source == signal.source && delayedSignal.Signal.value == signal.value && delayedSignal.Signal.sender == signal.sender)
				{
					flag = true;
					break;
				}
			}
			if (!flag)
			{
				delayedSignals.Add((signal, connection));
				CoroutineManager.StartCoroutine(DelaySignal(signal, connection));
			}
			return;
		}
		if (connection.Effects != null && signal.value != "0" && !string.IsNullOrEmpty(signal.value))
		{
			foreach (StatusEffect effect in connection.Effects)
			{
				if (!(condition <= 0f) || effect.type == ActionType.OnBroken)
				{
					ApplyStatusEffect(effect, ActionType.OnUse, 1f / 60f);
				}
			}
		}
		ref Item source = ref signal.source;
		if (source == null)
		{
			source = this;
		}
		connection.SendSignal(signal);
	}

	private IEnumerable<CoroutineStatus> DelaySignal(Signal signal, Connection connection)
	{
		do
		{
			yield return CoroutineStatus.Running;
		}
		while (CoroutineManager.DeltaTime <= 0f);
		delayedSignals.Remove((signal, connection));
		connection.SendSignal(signal);
		yield return CoroutineStatus.Success;
	}

	public bool IsInsideTrigger(Vector2 worldPosition)
	{
		Rectangle transformedTrigger;
		return IsInsideTrigger(worldPosition, out transformedTrigger);
	}

	public bool IsInsideTrigger(Vector2 worldPosition, out Rectangle transformedTrigger)
	{
		ImmutableArray<Rectangle>.Enumerator enumerator = Prefab.Triggers.GetEnumerator();
		while (enumerator.MoveNext())
		{
			Rectangle current = enumerator.Current;
			transformedTrigger = TransformTrigger(current, world: true);
			if (Submarine.RectContains(transformedTrigger, worldPosition))
			{
				return true;
			}
		}
		transformedTrigger = Rectangle.Empty;
		return false;
	}

	public bool CanClientAccess(Client c)
	{
		if (c != null && c.Character != null)
		{
			return c.Character.CanInteractWith(this);
		}
		return false;
	}

	public bool TryInteract(Character user, bool ignoreRequiredItems = false, bool forceSelectKey = false, bool forceUseKey = false)
	{
		CampaignMode.InteractionType value = CampaignInteractionType;
		Client client = GameMain.Server.ConnectedClients.Find((Client c) => c.Character == user);
		if (client != null && !campaignInteractionTypePerClient.TryGetValue(client, out value))
		{
			value = CampaignMode.InteractionType.None;
		}
		if (CampaignMode.BlocksInteraction(value))
		{
			return false;
		}
		bool flag = false;
		bool flag2 = false;
		if (!IsInteractable(user))
		{
			return false;
		}
		foreach (ItemComponent component in components)
		{
			bool flag3 = false;
			bool flag4 = false;
			if (!(component is Ladder) && user.IsKeyDown(InputType.Aim))
			{
				flag3 = false;
				flag4 = false;
			}
			else if (forceSelectKey)
			{
				if (component.PickKey == InputType.Select)
				{
					flag3 = true;
				}
				if (component.SelectKey == InputType.Select)
				{
					flag4 = true;
				}
			}
			else if (forceUseKey)
			{
				if (component.PickKey == InputType.Use)
				{
					flag3 = true;
				}
				if (component.SelectKey == InputType.Use)
				{
					flag4 = true;
				}
			}
			else
			{
				flag3 = user.IsKeyHit(component.PickKey);
				flag4 = user.IsKeyHit(component.SelectKey);
			}
			if (!flag3 && !flag4)
			{
				continue;
			}
			bool addMessage = false;
			if ((ignoreRequiredItems || component.HasRequiredItems(user, addMessage)) && ((component.CanBePicked && flag3 && component.Pick(user)) || (component.CanBeSelected && flag4 && component.Select(user))))
			{
				flag = true;
				component.ApplyStatusEffects(ActionType.OnPicked, 1f, user);
				if (component.CanBeSelected && !(component is Door))
				{
					flag2 = true;
				}
			}
		}
		if (ParentInventory?.Owner == user && GetComponent<ItemContainer>() != null)
		{
			flag2 = false;
		}
		if (!flag)
		{
			return false;
		}
		OnInteract?.Invoke();
		if (user != null)
		{
			if (user.SelectedItem == this)
			{
				if (user.IsKeyHit(InputType.Select) || forceSelectKey)
				{
					user.SelectedItem = null;
				}
			}
			else if (user.SelectedSecondaryItem == this)
			{
				if (user.IsKeyHit(InputType.Select) || forceSelectKey)
				{
					user.SelectedSecondaryItem = null;
				}
			}
			else if (flag2)
			{
				if (IsSecondaryItem)
				{
					user.SelectedSecondaryItem = this;
				}
				else
				{
					user.SelectedItem = this;
				}
			}
		}
		if (Container != null)
		{
			Container.RemoveContained(this);
		}
		return true;
	}

	public float GetContainedItemConditionPercentage()
	{
		if (ownInventory == null)
		{
			return -1f;
		}
		float num = 0f;
		float num2 = 0f;
		foreach (Item containedItem in ContainedItems)
		{
			num += containedItem.condition;
			num2 += containedItem.MaxCondition;
		}
		if (num2 > 0f)
		{
			return num / num2;
		}
		return -1f;
	}

	public void Use(float deltaTime, Character user = null, Limb targetLimb = null, Entity useTarget = null, Character userForOnUsedEvent = null)
	{
		if ((RequireAimToUse && (user == null || !user.IsKeyDown(InputType.Aim))) || condition <= 0f)
		{
			return;
		}
		bool flag = false;
		foreach (ItemComponent component in components)
		{
			bool addMessage = false;
			if (component.HasRequiredContainedItems(user, addMessage) && component.Use(deltaTime, user))
			{
				component.WasUsed = true;
				component.ApplyStatusEffects(ActionType.OnUse, deltaTime, user, targetLimb, useTarget, user);
				component.OnUsed.Invoke(new ItemComponent.ItemUseInfo(this, user ?? userForOnUsedEvent));
				if (component.DeleteOnUse)
				{
					flag = true;
				}
			}
		}
		if (flag)
		{
			Entity.Spawner.AddItemToRemoveQueue(this);
		}
	}

	public void SecondaryUse(float deltaTime, Character character = null)
	{
		if (condition <= 0f)
		{
			return;
		}
		bool flag = false;
		foreach (ItemComponent component in components)
		{
			bool addMessage = false;
			if (component.HasRequiredContainedItems(character, addMessage) && component.SecondaryUse(deltaTime, character))
			{
				component.WasSecondaryUsed = true;
				component.ApplyStatusEffects(ActionType.OnSecondaryUse, deltaTime, character, null, character, character);
				if (component.DeleteOnUse)
				{
					flag = true;
				}
			}
		}
		if (flag)
		{
			Entity.Spawner.AddItemToRemoveQueue(this);
		}
	}

	public void ApplyTreatment(Character user, Character character, Limb targetLimb)
	{
		if (character.IsDead || !UseInHealthInterface)
		{
			return;
		}
		if (Prefab.ContentPackage == ContentPackageManager.VanillaCorePackage && Rand.Range(0f, 1f) < 0.05f)
		{
			GameAnalyticsManager.AddDesignEvent("ApplyTreatment:" + Prefab.Identifier);
		}
		bool flag = false;
		foreach (ItemComponent component in components)
		{
			if (component.HasRequiredContainedItems(user, user == Character.Controlled))
			{
				ActionType actionType = ((Rand.Range(0f, 0.5f) < component.DegreeOfSuccess(user)) ? ActionType.OnSuccess : ActionType.OnFailure);
				component.WasUsed = true;
				component.ApplyStatusEffects(actionType, 1f, character, targetLimb, character, user);
				component.ApplyStatusEffects(ActionType.OnUse, 1f, character, targetLimb, character, user);
				NetworkMember networkMember = GameMain.NetworkMember;
				if (networkMember != null && networkMember.IsServer)
				{
					GameMain.NetworkMember.CreateEntityEvent(this, new ApplyStatusEffectEventData(actionType, component, character, targetLimb, character));
					GameMain.NetworkMember.CreateEntityEvent(this, new ApplyStatusEffectEventData(ActionType.OnUse, component, character, targetLimb, character));
				}
				if (component.DeleteOnUse)
				{
					flag = true;
				}
			}
		}
		if (user != null)
		{
			AbilityApplyTreatment abilityObject = new AbilityApplyTreatment(user, character, this, targetLimb);
			user.CheckTalents(AbilityEffectType.OnApplyTreatment, abilityObject);
		}
		if (flag)
		{
			Entity.Spawner?.AddItemToRemoveQueue(this);
		}
	}

	public bool Combine(Item item, Character user)
	{
		if (item == this)
		{
			return false;
		}
		bool result = false;
		foreach (ItemComponent component in components)
		{
			if (component.Combine(item, user))
			{
				result = true;
			}
		}
		return result;
	}

	public void Drop(Character dropper, bool createNetworkEvent = true, bool setTransform = true)
	{
		if (createNetworkEvent && parentInventory != null && !parentInventory.Owner.Removed && !base.Removed && GameMain.NetworkMember != null && (GameMain.NetworkMember.IsServer || Character.Controlled == dropper))
		{
			parentInventory.CreateNetworkEvent();
			PositionUpdateInterval = 0f;
		}
		if (body != null)
		{
			IsActive = true;
			body.Enabled = true;
			body.PhysEnabled = true;
			body.ResetDynamics();
			if (dropper != null)
			{
				if (body.Removed)
				{
					DebugConsole.ThrowError("Failed to drop the item \"" + Name + "\" (body has been removed" + (base.Removed ? ", item has been removed)" : ")"));
				}
				else if (setTransform)
				{
					body.SetTransformIgnoreContacts(dropper.SimPosition, 0f);
				}
			}
		}
		foreach (ItemComponent component in components)
		{
			component.Drop(dropper, setTransform);
		}
		if (Container != null)
		{
			if (setTransform)
			{
				SetTransform(Container.SimPosition, 0f);
			}
			Container.RemoveContained(this);
			Container = null;
		}
		if (ParentInventory != null)
		{
			ParentInventory.RemoveItem(this);
			ParentInventory = null;
		}
		transformDirty = true;
		SetContainedItemPositions();
	}

	public void CreateDroppedStack(IEnumerable<Item> items, bool allowClientExecute)
	{
		if (!allowClientExecute)
		{
			NetworkMember networkMember = GameMain.NetworkMember;
			if (networkMember != null && networkMember.IsClient)
			{
				return;
			}
		}
		int num = items.Count();
		if (num == 1)
		{
			return;
		}
		if (items.DistinctBy((Item it) => it.Prefab).Count() > 1)
		{
			DebugConsole.ThrowError("Attempted to create a dropped stack of multiple different items (" + string.Join(", ", items.DistinctBy((Item it) => it.Prefab)) + ")\n" + Environment.StackTrace);
			return;
		}
		if (items.Any((Item it) => it.body == null))
		{
			DebugConsole.ThrowError($"Attempted to create a dropped stack for an item with no body ({items.First().Prefab.Identifier})\n{Environment.StackTrace}");
			return;
		}
		if (items.None())
		{
			DebugConsole.ThrowError("Attempted to create a dropped stack of an empty list of items.\n" + Environment.StackTrace);
			return;
		}
		int maxStackSize = items.First().Prefab.MaxStackSize;
		if (num > maxStackSize)
		{
			for (int num2 = 0; (float)num2 < MathF.Ceiling(num / maxStackSize); num2++)
			{
				int num3 = num2 * maxStackSize;
				items.ElementAt(num3).CreateDroppedStack(items.Skip(num3).Take(maxStackSize), allowClientExecute);
			}
			return;
		}
		if (droppedStack == null)
		{
			droppedStack = new List<Item>();
		}
		foreach (Item item in items)
		{
			if (!droppedStack.Contains(item))
			{
				droppedStack.Add(item);
			}
		}
		SetDroppedStackItemStates();
		NetworkMember networkMember2 = GameMain.NetworkMember;
		if (networkMember2 != null && networkMember2.IsServer)
		{
			networkMember2.CreateEntityEvent(this, new DroppedStackEventData(droppedStack));
		}
	}

	private void RemoveFromDroppedStack(bool allowClientExecute)
	{
		if (!allowClientExecute)
		{
			NetworkMember networkMember = GameMain.NetworkMember;
			if (networkMember != null && networkMember.IsClient)
			{
				return;
			}
		}
		if (droppedStack != null)
		{
			body.Enabled = ParentInventory == null;
			isDroppedStackOwner = false;
			droppedStack.Remove(this);
			SetDroppedStackItemStates();
			droppedStack = null;
			NetworkMember networkMember2 = GameMain.NetworkMember;
			if (networkMember2 != null && networkMember2.IsServer && !base.Removed)
			{
				networkMember2.CreateEntityEvent(this, new DroppedStackEventData(Enumerable.Empty<Item>()));
			}
		}
	}

	private void SetDroppedStackItemStates()
	{
		if (droppedStack == null)
		{
			return;
		}
		bool flag = true;
		foreach (Item item in droppedStack)
		{
			item.droppedStack = droppedStack;
			item.isDroppedStackOwner = flag;
			if (item.body != null)
			{
				PhysicsBody physicsBody = item.body;
				bool enabled = (item.body.PhysEnabled = flag);
				physicsBody.Enabled = enabled;
				if (flag)
				{
					item.IsActive = true;
					item.body.ResetDynamics();
				}
			}
			flag = false;
		}
	}

	public IEnumerable<Item> GetStackedItems()
	{
		yield return this;
		foreach (Item item in DroppedStack)
		{
			if (item != this)
			{
				yield return item;
			}
		}
		if (ParentInventory == null)
		{
			yield break;
		}
		int index = ParentInventory.FindIndex(this);
		foreach (Item item2 in ParentInventory.GetItemsAt(index))
		{
			if (item2 != this)
			{
				yield return item2;
			}
		}
	}

	public void Equip(Character character)
	{
		if (base.Removed)
		{
			DebugConsole.ThrowError("Tried to equip a removed item (" + Name + ").\n" + Environment.StackTrace.CleanupStackTrace());
			return;
		}
		foreach (ItemComponent component in components)
		{
			component.Equip(character);
		}
		CharacterHUD.RecreateHudTextsIfControlling(character);
	}

	public void Unequip(Character character)
	{
		foreach (ItemComponent component in components)
		{
			component.Unequip(character);
		}
		CharacterHUD.RecreateHudTextsIfControlling(character);
	}

	public List<(object obj, SerializableProperty property)> GetProperties<T>()
	{
		List<(object, SerializableProperty)> list = new List<(object, SerializableProperty)>();
		List<SerializableProperty> properties = SerializableProperty.GetProperties<T>(this);
		foreach (SerializableProperty item in properties)
		{
			list.Add((this, item));
		}
		foreach (ItemComponent component in components)
		{
			List<SerializableProperty> properties2 = SerializableProperty.GetProperties<T>(component);
			foreach (SerializableProperty item2 in properties2)
			{
				list.Add((component, item2));
			}
		}
		return list;
	}

	private void WritePropertyChange(IWriteMessage msg, ChangePropertyEventData extraData, bool inGameEditableOnly)
	{
		List<(object, SerializableProperty)> list = (inGameEditableOnly ? GetInGameEditableProperties(ignoreConditions: true) : GetProperties<Editable>());
		SerializableProperty property = extraData.SerializableProperty;
		ISerializableEntity entity = extraData.Entity;
		if (property != null)
		{
			if (list.Count > 1)
			{
				if (list.None<(object, SerializableProperty)>(((object obj, SerializableProperty property) p) => p.property == property && p.obj == entity))
				{
					throw new Exception($"Could not find the property \"{property.Name}\" in \"{entity.Name ?? "null"}\"");
				}
				msg.WriteIdentifier(property.Name.ToIdentifier());
			}
			object value = property.GetValue(entity);
			if (value is string val)
			{
				msg.WriteString(val);
				return;
			}
			if (value is Identifier val2)
			{
				msg.WriteIdentifier(val2);
				return;
			}
			if (value is float val3)
			{
				msg.WriteSingle(val3);
				return;
			}
			if (value is int val4)
			{
				msg.WriteInt32(val4);
				return;
			}
			if (value is bool val5)
			{
				msg.WriteBoolean(val5);
				return;
			}
			if (value is Color color)
			{
				msg.WriteByte(color.R);
				msg.WriteByte(color.G);
				msg.WriteByte(color.B);
				msg.WriteByte(color.A);
				return;
			}
			if (value is Vector2 vector)
			{
				msg.WriteSingle(vector.X);
				msg.WriteSingle(vector.Y);
				return;
			}
			if (value is Vector3 vector2)
			{
				msg.WriteSingle(vector2.X);
				msg.WriteSingle(vector2.Y);
				msg.WriteSingle(vector2.Z);
				return;
			}
			if (value is Vector4 vector3)
			{
				msg.WriteSingle(vector3.X);
				msg.WriteSingle(vector3.Y);
				msg.WriteSingle(vector3.Z);
				msg.WriteSingle(vector3.W);
				return;
			}
			if (value is Point point)
			{
				msg.WriteInt32(point.X);
				msg.WriteInt32(point.Y);
				return;
			}
			if (value is Rectangle rectangle)
			{
				msg.WriteInt32(rectangle.X);
				msg.WriteInt32(rectangle.Y);
				msg.WriteInt32(rectangle.Width);
				msg.WriteInt32(rectangle.Height);
				return;
			}
			if (value is Enum)
			{
				msg.WriteInt32((int)value);
				return;
			}
			if (value is string[] array)
			{
				msg.WriteInt32(array.Length);
				for (int num = 0; num < array.Length; num++)
				{
					msg.WriteString(array[num] ?? "");
				}
				return;
			}
			throw new NotImplementedException("Serializing item properties of the type \"" + value.GetType()?.ToString() + "\" not supported");
		}
		throw new ArgumentException("Failed to write propery value - property \"" + ((property == null) ? "null" : property.Name) + "\" is not serializable.");
	}

	private List<(object obj, SerializableProperty property)> GetInGameEditableProperties(bool ignoreConditions = false)
	{
		if (ignoreConditions)
		{
			return GetProperties<ConditionallyEditable>().Union(GetProperties<InGameEditable>()).ToList();
		}
		return (from ce in GetProperties<ConditionallyEditable>()
			where ce.property.GetAttribute<ConditionallyEditable>().IsEditable(this)
			select ce).Union(GetProperties<InGameEditable>()).ToList();
	}

	private void ReadPropertyChange(IReadMessage msg, bool inGameEditableOnly, Client sender = null)
	{
		List<(object, SerializableProperty)> list = (inGameEditableOnly ? GetInGameEditableProperties(ignoreConditions: true) : GetProperties<Editable>());
		if (list.Count == 0)
		{
			return;
		}
		Identifier propertyIdentifier = msg.ReadIdentifier();
		int num = list.IndexOf<(object, SerializableProperty)>(((object obj, SerializableProperty property) p) => p.property.Name == propertyIdentifier);
		if (num < 0)
		{
			throw new Exception($"Error in {"ReadPropertyChange"}. Could not find the property \"{propertyIdentifier}\" in item \"{Prefab.Identifier}\" (property count: {list.Count}, in-game editable only: {inGameEditableOnly})");
		}
		bool flag = true;
		object item = list[num].Item1;
		SerializableProperty property = list[num].Item2;
		if (inGameEditableOnly && item is ItemComponent { AllowInGameEditing: false })
		{
			flag = false;
		}
		if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer)
		{
			bool flag2 = true;
			ConditionallyEditable attribute = property.GetAttribute<ConditionallyEditable>();
			if (attribute != null)
			{
				flag2 = attribute.IsEditable(this);
			}
			bool flag3 = false;
			CircuitBox circuitBox = Container?.GetComponent<CircuitBox>();
			flag3 = ((circuitBox == null || !Container.CanClientAccess(sender)) ? CanClientAccess(sender) : (!circuitBox.IsLocked()));
			if (!flag3 || !flag2)
			{
				flag = false;
			}
		}
		Type propertyType = property.PropertyType;
		string logValue = "";
		if (propertyType == typeof(string))
		{
			string text = msg.ReadString();
			Editable attribute2 = property.GetAttribute<Editable>();
			if (attribute2 != null && attribute2.MaxLength > 0 && text.Length > attribute2.MaxLength)
			{
				text = text.Substring(0, attribute2.MaxLength);
			}
			logValue = text;
			if (flag)
			{
				property.TrySetValue(item, text);
			}
		}
		else if (propertyType == typeof(Identifier))
		{
			Identifier identifier = msg.ReadIdentifier();
			logValue = identifier.Value;
			if (flag)
			{
				property.TrySetValue(item, identifier);
			}
		}
		else if (propertyType == typeof(float))
		{
			float value = msg.ReadSingle();
			logValue = value.ToString("G", CultureInfo.InvariantCulture);
			if (flag)
			{
				property.TrySetValue(item, value);
			}
		}
		else if (propertyType == typeof(int))
		{
			int value2 = msg.ReadInt32();
			logValue = value2.ToString();
			if (flag)
			{
				property.TrySetValue(item, value2);
			}
		}
		else if (propertyType == typeof(bool))
		{
			bool value3 = msg.ReadBoolean();
			logValue = value3.ToString();
			if (flag)
			{
				property.TrySetValue(item, value3);
			}
		}
		else if (propertyType == typeof(Color))
		{
			Color color = new Color(msg.ReadByte(), msg.ReadByte(), msg.ReadByte(), msg.ReadByte());
			logValue = XMLExtensions.ColorToString(color);
			if (flag)
			{
				property.TrySetValue(item, color);
			}
		}
		else if (propertyType == typeof(Vector2))
		{
			Vector2 vector = new Vector2(msg.ReadSingle(), msg.ReadSingle());
			logValue = XMLExtensions.Vector2ToString(vector);
			if (flag)
			{
				property.TrySetValue(item, vector);
			}
		}
		else if (propertyType == typeof(Vector3))
		{
			Vector3 vector2 = new Vector3(msg.ReadSingle(), msg.ReadSingle(), msg.ReadSingle());
			logValue = XMLExtensions.Vector3ToString(vector2);
			if (flag)
			{
				property.TrySetValue(item, vector2);
			}
		}
		else if (propertyType == typeof(Vector4))
		{
			Vector4 vector3 = new Vector4(msg.ReadSingle(), msg.ReadSingle(), msg.ReadSingle(), msg.ReadSingle());
			logValue = XMLExtensions.Vector4ToString(vector3);
			if (flag)
			{
				property.TrySetValue(item, vector3);
			}
		}
		else if (propertyType == typeof(Point))
		{
			Point point = new Point(msg.ReadInt32(), msg.ReadInt32());
			logValue = XMLExtensions.PointToString(point);
			if (flag)
			{
				property.TrySetValue(item, point);
			}
		}
		else if (propertyType == typeof(Rectangle))
		{
			Rectangle rectangle = new Rectangle(msg.ReadInt32(), msg.ReadInt32(), msg.ReadInt32(), msg.ReadInt32());
			logValue = XMLExtensions.RectToString(rectangle);
			if (flag)
			{
				property.TrySetValue(item, rectangle);
			}
		}
		else if (propertyType == typeof(string[]))
		{
			int num2 = msg.ReadInt32();
			string[] array = new string[num2];
			for (int num3 = 0; num3 < num2; num3++)
			{
				array[num3] = msg.ReadString();
			}
			if (flag)
			{
				property.TrySetValue(item, array);
			}
		}
		else
		{
			if (!typeof(Enum).IsAssignableFrom(propertyType))
			{
				return;
			}
			int value4 = msg.ReadInt32();
			try
			{
				if (flag)
				{
					property.TrySetValue(item, Enum.ToObject(propertyType, value4));
					logValue = property.GetValue(item).ToString();
				}
			}
			catch (Exception)
			{
				GameAnalyticsManager.AddErrorEventOnce("Item.ReadPropertyChange:" + Name + ":" + propertyType, GameAnalyticsManager.ErrorSeverity.Warning, "Failed to convert the int value \"" + value4 + "\" to " + propertyType?.ToString() + " (item " + Name + ")");
			}
		}
		if (flag)
		{
			if (logPropertyChangeCoroutine != null)
			{
				CoroutineManager.StopCoroutines(logPropertyChangeCoroutine);
			}
			logPropertyChangeCoroutine = CoroutineManager.Invoke(delegate
			{
				GameServer.Log($"{GameServer.CharacterLogName(sender.Character)} set the value \"{property.Name}\" of the item \"{Name}\" to \"{logValue}\".", ServerLog.MessageType.ItemInteraction);
			}, 1f);
		}
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember != null && networkMember.IsServer && item is ISerializableEntity entity)
		{
			GameMain.NetworkMember.CreateEntityEvent(this, new ChangePropertyEventData(property, entity));
		}
	}

	private void UpdateNetPosition(float deltaTime)
	{
		if (parentInventory != null || body == null || !body.Enabled || base.Removed)
		{
			PositionUpdateInterval = float.PositiveInfinity;
			return;
		}
		PositionUpdateInterval += deltaTime;
		float val = 30f;
		float num = body.LinearVelocity.LengthSquared();
		if (num > 100f)
		{
			val = 0.1f;
		}
		else if (num > 1f)
		{
			val = 0.25f;
		}
		else if (num > 0.0025000002f)
		{
			val = 1f;
		}
		PositionUpdateInterval = Math.Min(PositionUpdateInterval, val);
	}

	public static Item Load(ContentXElement element, Submarine submarine, IdRemap idRemap)
	{
		return Load(element, submarine, createNetworkEvent: false, idRemap);
	}

	public static Item Load(ContentXElement element, Submarine submarine, bool createNetworkEvent, IdRemap idRemap)
	{
		string value = element.GetAttribute("name").Value;
		Identifier identifier = element.GetAttributeIdentifier("identifier", Identifier.Empty);
		if (string.IsNullOrWhiteSpace(value) && identifier.IsEmpty)
		{
			string text = "Failed to load an item (both name and identifier were null):\n" + element.ToString();
			DebugConsole.ThrowError(text);
			GameAnalyticsManager.AddErrorEventOnce("Item.Load:NameAndIdentifierNull", GameAnalyticsManager.ErrorSeverity.Error, text);
			return null;
		}
		Identifier identifier2 = element.GetAttributeIdentifier("pendingswap", Identifier.Empty);
		ItemPrefab itemPrefab = null;
		ItemPrefab itemPrefab2 = null;
		if (!identifier2.IsEmpty)
		{
			Level loaded = Level.Loaded;
			if (loaded == null || loaded.Type != LevelData.LevelType.Outpost)
			{
				itemPrefab2 = ItemPrefab.Find(value, identifier);
				itemPrefab = ItemPrefab.Find(string.Empty, identifier2);
				identifier = identifier2;
				identifier2 = Identifier.Empty;
			}
		}
		ItemPrefab itemPrefab3 = ItemPrefab.Find(value, identifier);
		if (itemPrefab3 == null)
		{
			return null;
		}
		Rectangle attributeRect = element.GetAttributeRect("rect", Rectangle.Empty);
		Vector2 vector = new Vector2(attributeRect.X + attributeRect.Width / 2, attributeRect.Y - attributeRect.Height / 2);
		if (itemPrefab != null)
		{
			attributeRect.Width = (int)(itemPrefab3.Sprite.size.X * itemPrefab3.Scale);
			attributeRect.Height = (int)(itemPrefab3.Sprite.size.Y * itemPrefab3.Scale);
		}
		else if (attributeRect.Width == 0 && attributeRect.Height == 0)
		{
			attributeRect.Width = (int)(itemPrefab3.Size.X * itemPrefab3.Scale);
			attributeRect.Height = (int)(itemPrefab3.Size.Y * itemPrefab3.Scale);
		}
		Item item = new Item(attributeRect, itemPrefab3, submarine, callOnItemLoaded: false, idRemap.GetOffsetId(element));
		item.Submarine = submarine;
		item.linkedToID = new List<ushort>();
		item.PendingItemSwap = (identifier2.IsEmpty ? null : (MapEntityPrefab.Find(identifier2.Value) as ItemPrefab));
		Item item2 = item;
		if (createNetworkEvent)
		{
			Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item2));
		}
		foreach (XAttribute item3 in (itemPrefab?.ConfigElement ?? element).Attributes())
		{
			if (!item2.SerializableProperties.TryGetValue(item3.NameAsIdentifier(), out var value2))
			{
				continue;
			}
			bool flag = false;
			foreach (Serialize item4 in value2.Attributes.OfType<Serialize>())
			{
				if (item4.IsSaveable == IsPropertySaveable.Yes)
				{
					flag = true;
					break;
				}
			}
			if (!flag)
			{
				continue;
			}
			object value3 = value2.GetValue(item2);
			value2.TrySetValue(item2, item3.Value);
			if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer && value2.Attributes.OfType<Editable>().Any() && (submarine == null || !submarine.Loading) && !(value2.Name == "Tags") && !(value2.Name == "Condition") && !(value2.Name == "Description"))
			{
				object value4 = value2.GetValue(item2);
				if (value4 != null && !value4.Equals(value3))
				{
					GameMain.NetworkMember.CreateEntityEvent(item2, new ChangePropertyEventData(value2, item2));
				}
			}
		}
		item2.OnInsertedEffectsAppliedOnPreviousRound = item2.OnInsertedEffectsApplied;
		item2.ParseLinks(element, idRemap);
		bool attributeBool = element.GetAttributeBool("isoverride", def: false);
		bool flag2 = itemPrefab != null;
		bool flag3 = attributeBool != ItemPrefab.Prefabs.IsOverride(itemPrefab3) || flag2;
		List<ItemComponent> list = new List<ItemComponent>(item2.components);
		foreach (ContentXElement subElement in element.Elements())
		{
			string text2 = subElement.Name.ToString().ToLowerInvariant();
			if (!(text2 == "upgrade"))
			{
				if (text2 == "itemstats")
				{
					item2.StatManager.Load(subElement);
					continue;
				}
				ItemComponent itemComponent = list.Find((ItemComponent x) => x.Name == subElement.Name.ToString());
				if (itemComponent != null)
				{
					itemComponent.Load(subElement, flag3, idRemap, flag2);
					list.Remove(itemComponent);
				}
				continue;
			}
			Identifier attributeIdentifier = subElement.GetAttributeIdentifier("identifier", Identifier.Empty);
			UpgradePrefab upgradePrefab = UpgradePrefab.Find(attributeIdentifier);
			int attributeInt = subElement.GetAttributeInt("level", 1);
			if (upgradePrefab != null)
			{
				item2.AddUpgrade(new Upgrade(item2, upgradePrefab, attributeInt, (XElement?)(flag2 ? null : subElement)));
				continue;
			}
			DebugConsole.AddWarning($"An upgrade with identifier \"{attributeIdentifier}\" on {item2.Name} was not found. " + "It's effect will not be applied and won't be saved after the round ends.");
		}
		if (flag3 && !flag2)
		{
			item2.Scale = itemPrefab3.ConfigElement.GetAttributeFloat(item2.scale, "scale", "Scale");
		}
		item2.Upgrades.ForEach(delegate(Upgrade upgrade)
		{
			upgrade.ApplyUpgrade();
		});
		Identifier[] attributeIdentifierArray = element.GetAttributeIdentifierArray("availableswaps", Array.Empty<Identifier>());
		Identifier[] array = attributeIdentifierArray;
		foreach (Identifier identifier3 in array)
		{
			ItemPrefab itemPrefab4 = ItemPrefab.Find(string.Empty, identifier3);
			if (itemPrefab4 != null)
			{
				item2.AvailableSwaps.Add(itemPrefab4);
			}
		}
		if (element.GetAttributeBool("markedfordeconstruction", def: false))
		{
			_deconstructItems.Add(item2);
		}
		float rotation = item2.Rotation;
		if (element.GetAttributeBool("flippedx", def: false))
		{
			item2.FlipX(relativeToSub: false, force: true);
		}
		if (element.GetAttributeBool("flippedy", def: false))
		{
			item2.FlipY(relativeToSub: false, force: true);
		}
		item2.Rotation = rotation;
		if (itemPrefab != null)
		{
			item2.SpriteDepth = element.GetAttributeFloat("spritedepth", item2.SpriteDepth);
			item2.SpriteColor = element.GetAttributeColor("spritecolor", item2.SpriteColor);
			item2.Rotation = element.GetAttributeFloat("rotation", item2.Rotation);
			item2.PurchasedNewSwap = element.GetAttributeBool("purchasednewswap", def: false);
			float num2 = element.GetAttributeFloat(item2.scale, "scale", "Scale") / itemPrefab2.Scale;
			item2.Scale *= num2;
			if (itemPrefab2.SwappableItem != null && itemPrefab3.SwappableItem != null)
			{
				Vector2 point = (itemPrefab2.SwappableItem.SwapOrigin - itemPrefab2.Size / 2f) * element.GetAttributeFloat(item2.scale, "scale", "Scale");
				point.Y = 0f - point.Y;
				point = MathUtils.RotatePoint(point, 0f - item2.RotationRad);
				Vector2 vector2 = vector + point;
				Vector2 point2 = (itemPrefab3.SwappableItem.SwapOrigin - itemPrefab3.Size / 2f) * item2.Scale;
				point2.Y = 0f - point2.Y;
				point2 = MathUtils.RotatePoint(point2, 0f - item2.RotationRad);
				Vector2 vector3 = new Vector2(attributeRect.X + attributeRect.Width / 2, attributeRect.Y - attributeRect.Height / 2) + point2;
				item2.rect.Location -= (vector3 - vector2).ToPoint();
			}
			if (item2.PurchasedNewSwap && !string.IsNullOrEmpty(itemPrefab.SwappableItem?.SpawnWithId))
			{
				ItemContainer component = item2.GetComponent<ItemContainer>();
				if (component != null)
				{
					component.SpawnWithId = itemPrefab.SwappableItem.SpawnWithId;
				}
			}
			item2.PurchasedNewSwap = false;
		}
		Version version = submarine?.Info.GameVersion;
		if (element.Document?.Root != null && element.Document.Root.Name.ToString().Equals("gamesession", StringComparison.OrdinalIgnoreCase))
		{
			version = new Version(element.Document.Root.GetAttributeString("version", "0.0.0.0"));
		}
		float num3 = item2.condition;
		if (version != null)
		{
			SerializableProperty.UpgradeGameVersion(item2, item2.Prefab.ConfigElement, version);
		}
		if (element.GetAttribute("conditionpercentage") != null)
		{
			item2.condition = element.GetAttributeFloat("conditionpercentage", 100f) / 100f * item2.MaxCondition;
		}
		else
		{
			item2.condition = element.GetAttributeFloat("condition", item2.condition);
			if (item2.condition > 0f)
			{
				if (num3 >= item2.Prefab.Health)
				{
					item2.condition = item2.MaxCondition;
				}
				item2.condition = MathHelper.Clamp(item2.condition, 0f, item2.MaxCondition);
			}
		}
		item2.lastSentCondition = (item2.prevCondition = item2.condition);
		item2.RecalculateConditionValues();
		item2.SetActiveSprite();
		foreach (ItemComponent component2 in item2.components)
		{
			if (component2.Parent != null && component2.InheritParentIsActive)
			{
				component2.IsActive = component2.Parent.IsActive;
			}
			component2.OnItemLoaded();
		}
		item2.FullyInitialized = true;
		return item2;
	}

	private void ReplaceFromNetwork(ItemPrefab replacement, ushort newId)
	{
		Replace(replacement, Option.Some(newId), createEntityEvent: false);
	}

	public void ReplaceWithLinkedItems(ItemPrefab replacement)
	{
		Replace(replacement, Option.None, createEntityEvent: true);
	}

	private void Replace(ItemPrefab replacement, Option<ushort> newId, bool createEntityEvent)
	{
		Vector2 position = Position;
		Item item = new Item(replacement, Position, base.Submarine, newId.Fallback(0))
		{
			SpriteDepth = base.SpriteDepth,
			SpriteColor = SpriteColor,
			Rotation = Rotation
		};
		if (base.FlippedX)
		{
			item.FlipX(relativeToSub: false);
		}
		if (base.FlippedY)
		{
			item.FlipY(relativeToSub: false);
		}
		float num = Scale / Prefab.Scale;
		item.Scale *= num;
		if (Prefab.SwappableItem != null && replacement.SwappableItem != null)
		{
			Vector2 point = (Prefab.SwappableItem.SwapOrigin - Prefab.Size / 2f) * scale;
			point.Y = 0f - point.Y;
			point = MathUtils.RotatePoint(point, 0f - RotationRad);
			Vector2 vector = position + point;
			Vector2 point2 = (Prefab.SwappableItem.SwapOrigin - Prefab.Size / 2f) * Scale;
			point2.Y = 0f - point2.Y;
			point2 = MathUtils.RotatePoint(point2, 0f - RotationRad);
			Vector2 vector2 = new Vector2((float)rect.X + (float)rect.Width / 2f, (float)rect.Y - (float)rect.Height / 2f) + point2;
			item.rect.Location -= (vector2 - vector).ToPoint();
		}
		if (!string.IsNullOrEmpty(Prefab.SwappableItem?.SpawnWithId))
		{
			ItemContainer component = item.GetComponent<ItemContainer>();
			if (component != null)
			{
				component.SpawnWithId = Prefab.SwappableItem.SpawnWithId;
			}
		}
		foreach (ItemComponent originalComponent in components)
		{
			List<ItemComponent> list = components.Where((ItemComponent c) => c.GetType() == originalComponent.GetType()).ToList();
			List<ItemComponent> list2 = item.components.Where((ItemComponent c) => c.GetType() == originalComponent.GetType()).ToList();
			int num2 = list.IndexOf(originalComponent);
			if (num2 >= list2.Count)
			{
				continue;
			}
			ItemComponent itemComponent = list2[num2];
			foreach (KeyValuePair<Identifier, SerializableProperty> serializableProperty in originalComponent.SerializableProperties)
			{
				if (!serializableProperty.Value.OverridePrefabValues)
				{
					Editable attribute = serializableProperty.Value.GetAttribute<Editable>();
					if (attribute == null || !attribute.TransferToSwappedItem)
					{
						continue;
					}
				}
				itemComponent.SerializableProperties[serializableProperty.Key].TrySetValue(itemComponent, serializableProperty.Value.GetValue(originalComponent));
			}
		}
		foreach (MapEntity item2 in linkedTo)
		{
			item.linkedTo.Add(item2);
			if (item2.linkedTo.Contains(this))
			{
				item2.linkedTo.Add(item);
			}
		}
		ConnectionPanel component2 = GetComponent<ConnectionPanel>();
		ConnectionPanel component3 = item.GetComponent<ConnectionPanel>();
		if (component2 != null && component3 != null)
		{
			foreach (Connection connection2 in component2.Connections)
			{
				foreach (Wire wire in connection2.Wires)
				{
					int connectionIndex = wire.Connections.IndexOf(connection2);
					wire.RemoveConnection(this);
					int num3 = connection2.ConnectionPanel.Connections.IndexOf(connection2);
					if (num3 < 0 || num3 >= component3.Connections.Count)
					{
						DebugConsole.AddWarning($"Failed to move a wire from the connection {connection2.Name} when swapping the item {Name} with {item.Name}. The new item probably does not have the same number of connections as the previous one.");
					}
					else
					{
						Connection connection = component3.Connections[num3];
						wire.Connect(connection, connectionIndex, addNode: false);
						connection.ConnectWire(wire);
					}
				}
			}
		}
		if (newId.IsNone() && replacement.SwappableItem != null)
		{
			Dictionary<Item, ItemPrefab> connectedItemsToSwap = item.GetConnectedItemsToSwap(replacement.SwappableItem);
			foreach (KeyValuePair<Item, ItemPrefab> item3 in connectedItemsToSwap)
			{
				Item key = item3.Key;
				ItemPrefab value = item3.Value;
				key.Replace(value, Option.None, createEntityEvent);
			}
		}
		if (createEntityEvent)
		{
			GameMain.Server?.CreateEntityEvent(this, new SwapItemEventData(item.Prefab, item.ID));
		}
		Remove();
	}

	public Dictionary<Item, ItemPrefab> GetConnectedItemsToSwap(SwappableItem swappingTo)
	{
		Dictionary<Item, ItemPrefab> dictionary = new Dictionary<Item, ItemPrefab>();
		foreach (var (tag, identifier) in swappingTo.ConnectedItemsToSwap)
		{
			if (!(MapEntityPrefab.FindByIdentifier(identifier) is ItemPrefab value))
			{
				continue;
			}
			foreach (MapEntity item2 in linkedTo)
			{
				if (item2 is Item item && item.HasTag(tag))
				{
					dictionary.Add(item, value);
				}
			}
			ConnectionPanel component = GetComponent<ConnectionPanel>();
			if (component == null)
			{
				continue;
			}
			foreach (Connection connection in component.Connections)
			{
				foreach (ItemComponent item3 in GetConnectedComponentsRecursive<ItemComponent>(connection))
				{
					if (!dictionary.ContainsKey(item3.Item) && item3.Item.HasTag(tag))
					{
						dictionary.Add(item3.Item, value);
					}
				}
			}
		}
		return dictionary;
	}

	public override XElement Save(XElement parentElement)
	{
		XElement xElement = new XElement("Item");
		xElement.Add(new XAttribute("name", Prefab.OriginalName), new XAttribute("identifier", Prefab.Identifier), new XAttribute("ID", ID), new XAttribute("markedfordeconstruction", _deconstructItems.Contains(this)));
		if (PendingItemSwap != null)
		{
			xElement.Add(new XAttribute("pendingswap", PendingItemSwap.Identifier));
		}
		if (Rotation != 0f)
		{
			xElement.Add(new XAttribute("rotation", Rotation));
		}
		if (ItemPrefab.Prefabs.IsOverride(Prefab))
		{
			xElement.Add(new XAttribute("isoverride", "true"));
		}
		if (base.FlippedX)
		{
			xElement.Add(new XAttribute("flippedx", true));
		}
		if (base.FlippedY)
		{
			xElement.Add(new XAttribute("flippedy", true));
		}
		if (AvailableSwaps.Any())
		{
			xElement.Add(new XAttribute("availableswaps", string.Join(',', AvailableSwaps.Select((ItemPrefab s) => s.Identifier))));
		}
		if (!MathUtils.NearlyEqual(healthMultiplier, 1f))
		{
			xElement.Add(new XAttribute("healthmultiplier", HealthMultiplier.ToString("G", CultureInfo.InvariantCulture)));
		}
		Item item = RootContainer ?? this;
		Vector2 vector = ((base.Submarine == null) ? Vector2.Zero : base.Submarine.HiddenSubPosition);
		int num = (base.ResizeHorizontal ? rect.Width : defaultRect.Width);
		int num2 = (base.ResizeVertical ? rect.Height : defaultRect.Height);
		xElement.Add(new XAttribute("rect", (int)((float)rect.X - vector.X) + "," + (int)((float)rect.Y - vector.Y) + "," + num + "," + num2));
		if (linkedTo != null && linkedTo.Count > 0)
		{
			bool isOutpost = base.Submarine != null && base.Submarine.Info.IsOutpost;
			IEnumerable<MapEntity> source = linkedTo.Where((MapEntity l) => l.ShouldBeSaved && l.Removed == base.Removed && (l.Submarine == null || l.Submarine.Info.IsOutpost == isOutpost));
			xElement.Add(new XAttribute("linked", string.Join(",", source.Select((MapEntity l) => l.ID.ToString()))));
		}
		SerializableProperty.SerializeProperties(this, xElement);
		foreach (ItemComponent component in components)
		{
			component.Save(xElement);
		}
		foreach (Upgrade upgrade in Upgrades)
		{
			upgrade.Save(xElement);
		}
		statManager?.Save(xElement);
		xElement.Add(new XAttribute("conditionpercentage", ConditionPercentage.ToString("G", CultureInfo.InvariantCulture)));
		xElement.GetAttribute("condition")?.Remove();
		parentElement.Add(xElement);
		return xElement;
	}

	public virtual void Reset()
	{
		Holdable component = GetComponent<Holdable>();
		bool flag = component?.Attached ?? false;
		SerializableProperties = SerializableProperty.DeserializeProperties(this, Prefab.ConfigElement);
		Sprite.ReloadXML();
		base.SpriteDepth = Sprite.Depth;
		condition = MaxCondition;
		components.ForEach(delegate(ItemComponent c)
		{
			c.Reset();
		});
		if (flag)
		{
			component.AttachToWall();
		}
	}

	public override void OnMapLoaded()
	{
		FindHull();
		foreach (ItemComponent component in components)
		{
			component.OnMapLoaded();
		}
	}

	public override void ShallowRemove()
	{
		base.ShallowRemove();
		foreach (ItemComponent component in components)
		{
			component.ShallowRemove();
		}
		RemoveFromLists();
		if (body != null)
		{
			body.Remove();
			body = null;
		}
	}

	public override void Remove()
	{
		if (base.Removed)
		{
			DebugConsole.ThrowError("Attempting to remove an already removed item (" + Name + ")\n" + Environment.StackTrace.CleanupStackTrace());
			return;
		}
		DebugConsole.Log("Removing item " + Name + " (ID: " + ID + ")");
		base.Remove();
		foreach (Character character in Character.CharacterList)
		{
			if (character.SelectedItem == this)
			{
				character.SelectedItem = null;
			}
			if (character.SelectedSecondaryItem == this)
			{
				character.SelectedSecondaryItem = null;
			}
		}
		Door component = GetComponent<Door>();
		Ladder component2 = GetComponent<Ladder>();
		if (component != null || component2 != null)
		{
			foreach (WayPoint wayPoint in WayPoint.WayPointList)
			{
				if (component != null && wayPoint.ConnectedDoor == component)
				{
					wayPoint.ConnectedGap = null;
				}
				if (component2 != null && wayPoint.Ladders == component2)
				{
					wayPoint.Ladders = null;
				}
			}
		}
		connections?.Clear();
		if (parentInventory != null)
		{
			if (parentInventory is CharacterInventory characterInventory)
			{
				characterInventory.RemoveItem(this, tryEquipFromSameStack: true);
			}
			else
			{
				parentInventory.RemoveItem(this);
			}
			parentInventory = null;
		}
		foreach (ItemComponent component3 in components)
		{
			component3.Remove();
		}
		RemoveFromLists();
		if (body != null)
		{
			body.Remove();
			body = null;
		}
		CurrentHull = null;
		if (StaticFixtures != null)
		{
			foreach (Fixture staticFixture in StaticFixtures)
			{
				if (staticFixture.Body?.World != null)
				{
					staticFixture.Body.Remove(staticFixture);
				}
			}
			StaticFixtures.Clear();
		}
		foreach (Item item in ItemList)
		{
			if (item.linkedTo.Contains(this))
			{
				item.linkedTo.Remove(this);
			}
		}
	}

	private void RemoveFromLists()
	{
		ItemList.Remove(this);
		_dangerousItems.Remove(this);
		_repairableItems.Remove(this);
		_sonarVisibleItems.Remove(this);
		_cleanableItems.Remove(this);
		_deconstructItems.Remove(this);
		_turretTargetItems.Remove(this);
		_chairItems.Remove(this);
		RemoveFromDroppedStack(allowClientExecute: true);
	}

	public static void RemoveByPrefab(ItemPrefab prefab)
	{
		if (ItemList == null)
		{
			return;
		}
		List<Item> list = new List<Item>(ItemList);
		foreach (Item item in list)
		{
			if (((MapEntity)item).Prefab == prefab)
			{
				item.Remove();
			}
		}
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
