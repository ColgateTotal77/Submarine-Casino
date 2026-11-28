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
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma.Items.Components;

internal class Fabricator : Powered, IServerSerializable, INetSerializable, IClientSerializable
{
	private enum SortBy
	{
		Category,
		Alphabetical,
		SkillRequirement,
		Price
	}

	private class ToolTip
	{
		public Rectangle TargetElement;

		public LocalizedString Tooltip;
	}

	private readonly record struct SelectedRecipe(Character User, FabricationRecipe SelectedItem, Option<float> OverrideRequiredTime);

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

	private GUIListBox itemList;

	private GUIFrame selectedItemFrame;

	private GUIFrame selectedItemReqsFrame;

	private GUILayoutGroup outputTopArea;

	private GUILayoutGroup paddedOutputArea;

	private GUITextBlock amountTextMax;

	private GUIScrollBar amountInput;

	private GUIButton activateButton;

	private GUITextBox itemFilterBox;

	private GUITickBox availableOnlyTickBox;

	private GUIDropDown sortByDropdown;

	private GUIComponent outputSlot;

	private GUIComponent inputInventoryHolder;

	private GUIComponent outputInventoryHolder;

	private readonly List<GUIButton> itemCategoryButtons = new List<GUIButton>();

	private MapEntityCategory? selectedItemCategory;

	private GUITextBlock requiresRecipeText;

	private GUITextBlock nothingToShowText;

	private FabricationRecipe selectedItem;

	private Character displayingForCharacter;

	private GUIComponent inSufficientPowerWarning;

	private FabricationRecipe pendingFabricatedItem;

	private ToolTip tooltip;

	private GUITextBlock requiredTimeBlock;

	private readonly Dictionary<FabricationRecipe.RequiredItem, int> missingIngredientCounts = new Dictionary<FabricationRecipe.RequiredItem, int>();

	private float ingredientHighlightTimer;

	private Option<SelectedRecipe> LastSelectedRecipe = Option.None;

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

	public GUIButton ActivateButton => activateButton;

	public FabricationRecipe SelectedItem => selectedItem;

	public Identifier SelectedItemIdentifier => SelectedItem?.TargetItem.Identifier ?? Identifier.Empty;

	[Serialize("FabricatorCreate", IsPropertySaveable.Yes, "", "", false)]
	public string CreateButtonText { get; set; }

	[Serialize("vendingmachine.outofstock", IsPropertySaveable.Yes, "", "", false)]
	public string FabricationLimitReachedText { get; set; }

	[Serialize(true, IsPropertySaveable.No, "", "", false)]
	public bool ShowSortByDropdown { get; set; }

	[Serialize(true, IsPropertySaveable.No, "", "", false)]
	public bool ShowAvailableOnlyTickBox { get; set; }

	[Serialize(true, IsPropertySaveable.No, "", "", false)]
	public bool ShowCategoryButtons { get; set; }

	public override bool RecreateGUIOnResolutionChange => true;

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
			}
		}
	}

	public ItemContainer InputContainer => inputContainer;

	public ItemContainer OutputContainer => outputContainer;

	protected override void OnResolutionChanged()
	{
		if (base.GuiFrame != null)
		{
			InitInventoryUIs();
		}
	}

	protected override void CreateGUI()
	{
		GUILayoutGroup gUILayoutGroup = new GUILayoutGroup(new RectTransform(new Vector2(0.95f, 0.9f), base.GuiFrame.RectTransform, Anchor.Center), isHorizontal: false, Anchor.TopCenter);
		RectTransform rectT = new RectTransform(new Vector2(1f, 0.05f), gUILayoutGroup.RectTransform);
		RichString text = item.Prefab.Name;
		GUIFont subHeadingFont = GUIStyle.SubHeadingFont;
		new GUITextBlock(rectT, text, null, subHeadingFont)
		{
			TextAlignment = Alignment.Center,
			AutoScaleVertical = true
		};
		GUILayoutGroup gUILayoutGroup2 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.95f), gUILayoutGroup.RectTransform, Anchor.Center), isHorizontal: true)
		{
			RelativeSpacing = 0.01f,
			Stretch = true,
			CanBeFocused = true
		};
		List<MapEntityCategory> list = Enum.GetValues<MapEntityCategory>().ToList();
		list.Remove(MapEntityCategory.None);
		list.RemoveAll((MapEntityCategory c) => fabricationRecipes.None(delegate(KeyValuePair<uint, FabricationRecipe> f)
		{
			ItemPrefab itemPrefab = f.Value?.TargetItem;
			return itemPrefab != null && itemPrefab.Category.HasFlag(c);
		}));
		itemCategoryButtons.Clear();
		if (ShowCategoryButtons && list.Count > 2)
		{
			GUILayoutGroup gUILayoutGroup3 = new GUILayoutGroup(new RectTransform(new Vector2(0.05f, 1f), gUILayoutGroup2.RectTransform))
			{
				RelativeSpacing = 0.01f
			};
			int value = Math.Min(gUILayoutGroup3.Rect.Width, gUILayoutGroup3.Rect.Height / list.Count);
			GUIButton gUIButton = new GUIButton(new RectTransform(new Point(value), gUILayoutGroup3.RectTransform), Alignment.Center, "CategoryButton.All")
			{
				ToolTip = TextManager.Get("MapEntityCategory.All"),
				OnClicked = OnClickedCategoryButton
			};
			itemCategoryButtons.Add(gUIButton);
			foreach (MapEntityCategory item in list)
			{
				gUIButton = new GUIButton(new RectTransform(new Point(value), gUILayoutGroup3.RectTransform), Alignment.Center, "CategoryButton." + item)
				{
					ToolTip = TextManager.Get("MapEntityCategory." + item),
					UserData = item,
					OnClicked = OnClickedCategoryButton
				};
				itemCategoryButtons.Add(gUIButton);
			}
			foreach (GUIButton btn in itemCategoryButtons)
			{
				btn.RectTransform.SizeChanged += delegate
				{
					if (btn.Frame.sprites != null && btn.Frame.sprites.TryGetValue(GUIComponent.ComponentState.None, out var value2))
					{
						UISprite uISprite = value2?.First();
						if (uISprite != null)
						{
							btn.RectTransform.NonScaledSize = new Point(btn.Rect.Width, (int)((float)btn.Rect.Width * ((float)uISprite.Sprite.SourceRect.Height / (float)uISprite.Sprite.SourceRect.Width)));
						}
					}
				};
			}
		}
		GUILayoutGroup gUILayoutGroup4 = new GUILayoutGroup(new RectTransform(Vector2.One, gUILayoutGroup2.RectTransform), isHorizontal: false, Anchor.TopCenter)
		{
			RelativeSpacing = 0.02f,
			Stretch = true,
			CanBeFocused = true
		};
		GUIFrame gUIFrame = new GUIFrame(new RectTransform(new Vector2(1f, 0.8f), gUILayoutGroup4.RectTransform), "InnerFrameDark");
		GUILayoutGroup gUILayoutGroup5 = new GUILayoutGroup(new RectTransform(new Vector2(0.5f, 1f), gUIFrame.RectTransform), isHorizontal: false, Anchor.Center);
		GUILayoutGroup gUILayoutGroup6 = new GUILayoutGroup(new RectTransform(new Vector2(0.9f, 0.95f), gUILayoutGroup5.RectTransform))
		{
			Stretch = true
		};
		GUILayoutGroup gUILayoutGroup7 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.15f), gUILayoutGroup6.RectTransform), isHorizontal: true)
		{
			Stretch = true,
			RelativeSpacing = 0.03f,
			UserData = "filterarea"
		};
		RectTransform rectT2 = new RectTransform(new Vector2(0.4f, 1f), gUILayoutGroup7.RectTransform);
		RichString text2 = TextManager.Get("serverlog.filter");
		subHeadingFont = GUIStyle.SubHeadingFont;
		new GUITextBlock(rectT2, text2, null, subHeadingFont, Alignment.CenterLeft)
		{
			Padding = Vector4.Zero,
			AutoScaleVertical = true
		};
		itemFilterBox = new GUITextBox(new RectTransform(new Vector2(0.8f, 1f), gUILayoutGroup7.RectTransform), "", null, null, Alignment.Left, wrap: false, "", null, createClearButton: true)
		{
			OverflowClip = true
		};
		itemFilterBox.OnTextChanged += delegate(GUITextBox textBox, string filter)
		{
			FilterEntities(selectedItemCategory, filter);
			return true;
		};
		gUILayoutGroup7.RectTransform.MinSize = new Point(0, itemFilterBox.Rect.Height);
		gUILayoutGroup7.RectTransform.MaxSize = new Point(int.MaxValue, itemFilterBox.Rect.Height);
		GUILayoutGroup gUILayoutGroup8 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.15f), gUILayoutGroup6.RectTransform), isHorizontal: true)
		{
			Stretch = true,
			RelativeSpacing = 0.03f,
			Visible = ShowSortByDropdown,
			IgnoreLayoutGroups = !ShowSortByDropdown
		};
		RectTransform rectT3 = new RectTransform(new Vector2(0.4f, 1f), gUILayoutGroup8.RectTransform);
		RichString text3 = TextManager.Get("campaignstore.sortby");
		subHeadingFont = GUIStyle.SubHeadingFont;
		new GUITextBlock(rectT3, text3, null, subHeadingFont, Alignment.CenterLeft)
		{
			Padding = Vector4.Zero,
			AutoScaleVertical = true
		};
		sortByDropdown = new GUIDropDown(new RectTransform(new Vector2(0.8f, 1f), gUILayoutGroup8.RectTransform));
		SortBy[] values = Enum.GetValues<SortBy>();
		for (int num = 0; num < values.Length; num++)
		{
			SortBy sortBy = values[num];
			sortByDropdown.AddItem(TextManager.Get("fabricator.sortby." + sortBy), sortBy);
		}
		sortByDropdown.Select(0);
		GUIDropDown gUIDropDown = sortByDropdown;
		gUIDropDown.AfterSelected = (GUIDropDown.OnSelectedHandler)Delegate.Combine(gUIDropDown.AfterSelected, (GUIDropDown.OnSelectedHandler)delegate
		{
			FilterEntities(selectedItemCategory, itemFilterBox.Text);
			SortItems(Character.Controlled);
			return true;
		});
		gUILayoutGroup8.RectTransform.MinSize = new Point(0, sortByDropdown.Rect.Height);
		gUILayoutGroup8.RectTransform.MaxSize = new Point(int.MaxValue, sortByDropdown.Rect.Height);
		GUILayoutGroup gUILayoutGroup9 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.15f), gUILayoutGroup6.RectTransform), isHorizontal: true)
		{
			Stretch = true,
			Visible = ShowAvailableOnlyTickBox,
			IgnoreLayoutGroups = !ShowAvailableOnlyTickBox
		};
		RectTransform rectT4 = new RectTransform(new Vector2(0.4f, 1f), gUILayoutGroup9.RectTransform);
		RichString text4 = TextManager.Get("fabricator.onlyshowavailable");
		subHeadingFont = GUIStyle.SubHeadingFont;
		new GUITextBlock(rectT4, text4, null, subHeadingFont, Alignment.CenterLeft)
		{
			Padding = Vector4.Zero,
			AutoScaleVertical = true
		};
		availableOnlyTickBox = new GUITickBox(new RectTransform(new Vector2(1f), gUILayoutGroup9.RectTransform, Anchor.TopLeft, null, null, null, ScaleBasis.BothHeight), string.Empty)
		{
			ToolTip = TextManager.Get("fabricator.onlyshowavailable.tooltip")
		};
		GUITickBox gUITickBox = availableOnlyTickBox;
		gUITickBox.OnSelected = (GUITickBox.OnSelectedHandler)Delegate.Combine(gUITickBox.OnSelected, (GUITickBox.OnSelectedHandler)delegate
		{
			FilterEntities(selectedItemCategory, itemFilterBox.Text);
			return true;
		});
		availableOnlyTickBox.RectTransform.MinSize = new Point(availableOnlyTickBox.Rect.Height);
		availableOnlyTickBox.RectTransform.IsFixedSize = true;
		gUILayoutGroup9.RectTransform.MinSize = new Point(0, availableOnlyTickBox.Rect.Height);
		gUILayoutGroup9.RectTransform.MaxSize = new Point(int.MaxValue, availableOnlyTickBox.Rect.Height);
		itemList = new GUIListBox(new RectTransform(new Vector2(1f, 0.8f), gUILayoutGroup6.RectTransform), isHorizontal: false, null, null)
		{
			PlaySoundOnSelect = true,
			OnSelected = delegate(GUIComponent component, object userdata)
			{
				if (userdata is FabricationRecipe fabricationRecipe)
				{
					selectedItem = fabricationRecipe;
					SelectItem(Character.Controlled, selectedItem);
					return true;
				}
				return false;
			}
		};
		new GUIFrame(new RectTransform(new Vector2(0.01f, 0.9f), gUIFrame.RectTransform, Anchor.Center), "VerticalLine");
		GUILayoutGroup gUILayoutGroup10 = new GUILayoutGroup(new RectTransform(new Vector2(0.5f, 1f), gUIFrame.RectTransform, Anchor.TopRight), isHorizontal: false, Anchor.Center);
		paddedOutputArea = new GUILayoutGroup(new RectTransform(new Vector2(0.95f, 0.95f), gUILayoutGroup10.RectTransform))
		{
			Stretch = true
		};
		outputTopArea = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.5f), paddedOutputArea.RectTransform, Anchor.Center), isHorizontal: true);
		outputSlot = new GUIFrame(new RectTransform(new Vector2(0.4f, 0.4f), outputTopArea.RectTransform, Anchor.TopLeft, null, null, null, ScaleBasis.BothWidth), null);
		outputInventoryHolder = new GUIFrame(new RectTransform(new Vector2(1f, 1f), outputSlot.RectTransform, Anchor.BottomCenter), null);
		new GUICustomComponent(new RectTransform(Vector2.One, outputInventoryHolder.RectTransform), DrawOutputOverLay).CanBeFocused = false;
		selectedItemFrame = new GUIFrame(new RectTransform(new Vector2(0.6f, 1f), outputTopArea.RectTransform), null);
		selectedItemReqsFrame = new GUIFrame(new RectTransform(new Vector2(1f, 0.5f), paddedOutputArea.RectTransform), null);
		GUIFrame gUIFrame2 = new GUIFrame(new RectTransform(new Vector2(1f, 0.2f), gUILayoutGroup4.RectTransform), null);
		if (inputContainer.Capacity > 0)
		{
			GUILayoutGroup gUILayoutGroup11 = new GUILayoutGroup(new RectTransform(new Vector2(0.95f, 0.15f), gUIFrame2.RectTransform, Anchor.TopCenter), isHorizontal: true, Anchor.CenterLeft)
			{
				Stretch = true,
				RelativeSpacing = 0.03f
			};
			RectTransform rectT5 = new RectTransform(Vector2.One, gUILayoutGroup11.RectTransform);
			RichString text5 = TextManager.Get("fabricator.input", "uilabel.input");
			subHeadingFont = GUIStyle.SubHeadingFont;
			GUITextBlock gUITextBlock = new GUITextBlock(rectT5, text5, null, subHeadingFont)
			{
				Padding = Vector4.Zero
			};
			gUITextBlock.RectTransform.Resize(new Point((int)gUITextBlock.Font.MeasureString(gUITextBlock.Text).X, gUITextBlock.RectTransform.Rect.Height));
			new GUIFrame(new RectTransform(Vector2.One, gUILayoutGroup11.RectTransform), "HorizontalLine");
			GUILayoutGroup gUILayoutGroup12 = new GUILayoutGroup(new RectTransform(new Vector2(0.95f, 1f), gUIFrame2.RectTransform, Anchor.BottomCenter), isHorizontal: true, Anchor.BottomLeft);
			inputInventoryHolder = new GUIFrame(new RectTransform(new Vector2(0.7f, 1f), gUILayoutGroup12.RectTransform), null);
			new GUICustomComponent(new RectTransform(Vector2.One, inputInventoryHolder.RectTransform), DrawInputOverLay).CanBeFocused = false;
			GUILayoutGroup gUILayoutGroup13 = new GUILayoutGroup(new RectTransform(new Vector2(0.3f, 0.9f), gUILayoutGroup12.RectTransform))
			{
				Stretch = true,
				RelativeSpacing = 0.05f
			};
			GUILayoutGroup gUILayoutGroup14 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.4f), gUILayoutGroup13.RectTransform), isHorizontal: true, Anchor.CenterLeft)
			{
				Stretch = true
			};
			new GUITextBlock(new RectTransform(new Vector2(0.15f, 1f), gUILayoutGroup14.RectTransform), "1", null, null, Alignment.Center);
			amountInput = new GUIScrollBar(new RectTransform(new Vector2(0.7f, 1f), gUILayoutGroup14.RectTransform), 0.1f, null, "GUISlider")
			{
				OnMoved = delegate(GUIScrollBar scrollBar, float barScroll)
				{
					scrollBar.Step = 1f / Math.Max(scrollBar.Range.Y - 1f, 1f);
					AmountToFabricate = (int)MathF.Round(scrollBar.BarScrollValue);
					RefreshActivateButtonText();
					if (GameMain.Client != null)
					{
						pendingFabricatedItem = null;
						base.item.CreateClientEvent(this);
					}
					return true;
				}
			};
			amountTextMax = new GUITextBlock(new RectTransform(new Vector2(0.15f, 1f), gUILayoutGroup14.RectTransform), "1", null, null, Alignment.Center);
			activateButton = new GUIButton(new RectTransform(new Vector2(1f, 0.6f), gUILayoutGroup13.RectTransform), TextManager.Get(CreateButtonText), Alignment.Center, "DeviceButton")
			{
				OnClicked = StartButtonClicked,
				UserData = selectedItem,
				Enabled = false
			};
			new GUIFrame(new RectTransform(new Vector2(1f, 0.01f), gUILayoutGroup13.RectTransform), null);
		}
		else
		{
			gUIFrame2.RectTransform.RelativeSize = new Vector2(1f, 0.1f);
			activateButton = new GUIButton(new RectTransform(new Vector2(0.3f, 1f), gUIFrame2.RectTransform, Anchor.CenterRight), TextManager.Get(CreateButtonText), Alignment.Center, "DeviceButtonFixedSize")
			{
				OnClicked = StartButtonClicked,
				UserData = selectedItem,
				Enabled = false
			};
		}
		inSufficientPowerWarning = new GUITextBlock(new RectTransform(Vector2.One, activateButton.RectTransform), TextManager.Get("FabricatorNoPower"), GUIStyle.Orange, null, Alignment.Center, wrap: true, "OuterGlow", Color.Black)
		{
			HoverColor = Color.Black,
			IgnoreLayoutGroups = true,
			Visible = false,
			CanBeFocused = false
		};
		CreateRecipes();
		foreach (MapEntityCategory item2 in list)
		{
			new GUITextBlock(new RectTransform(new Vector2(1f, 0.15f), itemList.Content.RectTransform), TextManager.Get("MapEntityCategory." + item2), GUIStyle.TextColorBright)
			{
				CanBeFocused = false,
				UserData = item2,
				Visible = false
			};
		}
		requiresRecipeText = new GUITextBlock(new RectTransform(new Vector2(1f, 0.15f), itemList.Content.RectTransform), TextManager.Get("fabricatorrequiresrecipe"), Color.Red, GUIStyle.SubHeadingFont)
		{
			AutoScaleHorizontal = true,
			CanBeFocused = false
		};
		nothingToShowText = new GUITextBlock(new RectTransform(new Vector2(1f, 0.8f), itemList.Content.RectTransform), TextManager.Get("noitemsheader"), GUIStyle.TextColorDim, null, Alignment.Center)
		{
			CanBeFocused = false,
			Visible = false
		};
		SortItems(Character.Controlled);
		bool OnClickedCategoryButton(GUIButton button, object userData)
		{
			MapEntityCategory? category = ((!button.Selected) ? ((MapEntityCategory?)userData) : ((MapEntityCategory?)null));
			if (category.HasValue)
			{
				itemFilterBox.Text = "";
			}
			selectedItemCategory = category;
			FilterEntities(category, itemFilterBox.Text);
			return true;
		}
	}

	private void RefreshActivateButtonText()
	{
		if (amountInput == null)
		{
			activateButton.Text = TextManager.Get(IsActive ? "FabricatorCancel" : CreateButtonText);
			return;
		}
		activateButton.Text = (IsActive ? $"{TextManager.Get("FabricatorCancel")} ({amountRemaining})" : $"{TextManager.Get(CreateButtonText)} ({AmountToFabricate})");
	}

	private void SetRecipeTooltip(GUIComponent component, FabricationRecipe recipe)
	{
		if (!recipe.RequiresRecipe)
		{
			component.ToolTip = RichString.Rich(recipe.TargetItem.Description);
			return;
		}
		component.ToolTip = (AnyOneHasRecipeForItem(Character.Controlled, recipe.TargetItem) ? RichString.Rich(recipe.TargetItem.Description + "\n\n" + $"‖color:{XMLExtensions.ToStringHex(GUIStyle.Green)}‖{TextManager.Get("unlockedrecipe.true")}‖color:end‖") : RichString.Rich(recipe.TargetItem.Description + "\n\n" + $"‖color:{XMLExtensions.ToStringHex(GUIStyle.Red)}‖{TextManager.Get("fabricatorrequiresrecipe")}‖color:end‖"));
	}

	private void InitInventoryUIs()
	{
		if (inputInventoryHolder != null)
		{
			inputContainer.AllowUIOverlap = true;
			inputContainer.Inventory.DrawWhenEquipped = true;
			inputContainer.Inventory.RectTransform = inputInventoryHolder.RectTransform;
		}
		outputContainer.AllowUIOverlap = true;
		outputContainer.Inventory.DrawWhenEquipped = true;
		outputContainer.Inventory.RectTransform = outputInventoryHolder.RectTransform;
	}

	private static RichString GetRecipeNameAndAmount(FabricationRecipe fabricationRecipe)
	{
		if (fabricationRecipe == null)
		{
			return "";
		}
		if (fabricationRecipe.Amount > 1)
		{
			return TextManager.GetWithVariables("fabricationrecipenamewithamount", ("[name]", RichString.Rich(fabricationRecipe.DisplayName)), ("[amount]", fabricationRecipe.Amount.ToString()));
		}
		return RichString.Rich(fabricationRecipe.DisplayName);
	}

	private void SortItems(Character character)
	{
		SortBy sortBy = (SortBy)sortByDropdown.SelectedData;
		itemList.Content.RectTransform.SortChildren(delegate(RectTransform c1, RectTransform c2)
		{
			FabricationRecipe fabricationRecipe = c1.GUIComponent.UserData as FabricationRecipe;
			FabricationRecipe fabricationRecipe2 = c2.GUIComponent.UserData as FabricationRecipe;
			if (fabricationRecipe == null && fabricationRecipe2 == null)
			{
				return 0;
			}
			if (fabricationRecipe == null)
			{
				return -1;
			}
			if (fabricationRecipe2 == null)
			{
				return 1;
			}
			bool flag = MissingRequiredRecipe(fabricationRecipe, character);
			bool flag2 = MissingRequiredRecipe(fabricationRecipe2, character);
			if (flag != flag2)
			{
				return flag.CompareTo(flag2);
			}
			switch (sortBy)
			{
			case SortBy.Alphabetical:
				return string.Compare(fabricationRecipe.DisplayName.Value, fabricationRecipe2.DisplayName.Value);
			case SortBy.Category:
			{
				MapEntityCategory mapEntityCategory = EnumExtensions.GetIndividualFlags(fabricationRecipe.TargetItem.Category).FirstOrDefault();
				MapEntityCategory mapEntityCategory2 = EnumExtensions.GetIndividualFlags(fabricationRecipe2.TargetItem.Category).FirstOrDefault();
				if (mapEntityCategory == mapEntityCategory2)
				{
					return string.Compare(fabricationRecipe.DisplayName.Value, fabricationRecipe2.DisplayName.Value);
				}
				return mapEntityCategory.CompareTo(mapEntityCategory2);
			}
			case SortBy.SkillRequirement:
			{
				float a = fabricationRecipe.RequiredSkills.Sum((Skill skill) => skill.Level);
				float num2 = fabricationRecipe2.RequiredSkills.Sum((Skill skill) => skill.Level);
				if (MathUtils.NearlyEqual(a, num2))
				{
					return string.Compare(fabricationRecipe.DisplayName.Value, fabricationRecipe2.DisplayName.Value);
				}
				return a.CompareTo(num2);
			}
			case SortBy.Price:
			{
				float num = fabricationRecipe.TargetItem.DefaultPrice?.Price ?? 0;
				float b = fabricationRecipe2.TargetItem.DefaultPrice?.Price ?? 0;
				if (MathUtils.NearlyEqual(num, b))
				{
					return string.Compare(fabricationRecipe.DisplayName.Value, fabricationRecipe2.DisplayName.Value);
				}
				return b.CompareTo(num);
			}
			default:
				throw new NotImplementedException($"Sorting by {sortBy} has not been implemented.");
			}
		});
		if (sortBy == SortBy.Category)
		{
			foreach (GUIComponent item in itemList.Content.Children.Where((GUIComponent c) => c.UserData?.GetType() == typeof(MapEntityCategory)).ToList())
			{
				item.RectTransform.SetAsLastChild();
				MapEntityCategory category = (MapEntityCategory)item.UserData;
				GUIComponent gUIComponent = itemList.Content.Children.FirstOrDefault((GUIComponent c) => c.UserData is FabricationRecipe fabricationRecipe && EnumExtensions.GetIndividualFlags(fabricationRecipe.TargetItem.Category).FirstOrDefault() == category);
				if (gUIComponent != null)
				{
					item.RectTransform.RepositionChildInHierarchy(itemList.Content.GetChildIndex(gUIComponent));
					item.Visible = true;
				}
				else
				{
					item.Visible = false;
				}
			}
		}
		requiresRecipeText.RectTransform.SetAsLastChild();
		GUIComponent gUIComponent2 = itemList.Content.Children.FirstOrDefault((GUIComponent c) => c.UserData is FabricationRecipe fabricableItem && MissingRequiredRecipe(fabricableItem, character));
		if (gUIComponent2 != null)
		{
			requiresRecipeText.RectTransform.RepositionChildInHierarchy(itemList.Content.GetChildIndex(gUIComponent2));
			requiresRecipeText.Visible = true;
		}
		else
		{
			requiresRecipeText.Visible = false;
		}
		HideEmptyItemListCategories();
	}

	private void DrawInputOverLay(SpriteBatch spriteBatch, GUICustomComponent overlayComponent)
	{
		overlayComponent.RectTransform.SetAsLastChild();
		missingIngredientCounts.Clear();
		FabricationRecipe fabricationRecipe = fabricatedItem ?? selectedItem;
		if (fabricationRecipe == null)
		{
			return;
		}
		ImmutableArray<FabricationRecipe.RequiredItem>.Enumerator enumerator = fabricationRecipe.RequiredItems.GetEnumerator();
		while (enumerator.MoveNext())
		{
			FabricationRecipe.RequiredItem current = enumerator.Current;
			if (missingIngredientCounts.ContainsKey(current))
			{
				missingIngredientCounts[current] += current.Amount;
			}
			else
			{
				missingIngredientCounts[current] = current.Amount;
			}
		}
		foreach (Item item in inputContainer.Inventory.AllItems)
		{
			FabricationRecipe.RequiredItem requiredItem = missingIngredientCounts.Keys.FirstOrDefault((FabricationRecipe.RequiredItem mi) => mi.MatchesItem(item));
			if (requiredItem != null)
			{
				if (missingIngredientCounts[requiredItem] == 1)
				{
					missingIngredientCounts.Remove(requiredItem);
				}
				else
				{
					missingIngredientCounts[requiredItem]--;
				}
			}
		}
		if (ingredientHighlightTimer <= 0f)
		{
			foreach (Inventory linkedInventory in linkedInventories)
			{
				if (linkedInventory.visualSlots == null)
				{
					continue;
				}
				for (int num = 0; num < linkedInventory.Capacity; num++)
				{
					if (linkedInventory.visualSlots[num].HighlightTimer > 0f)
					{
						continue;
					}
					Item availableItem = linkedInventory.GetItemAt(num);
					if (availableItem == null)
					{
						continue;
					}
					if (missingIngredientCounts.Keys.Any((FabricationRecipe.RequiredItem it) => it.MatchesItem(availableItem)))
					{
						linkedInventory.visualSlots[num].ShowBorderHighlight(GUIStyle.Green, 0.5f, 0.5f, 0.2f);
					}
					else
					{
						if (availableItem.OwnInventory == null)
						{
							continue;
						}
						for (int num2 = 0; num2 < availableItem.OwnInventory.Capacity; num2++)
						{
							Item availableContainedItem = availableItem.OwnInventory.GetItemAt(num);
							if (availableContainedItem != null && missingIngredientCounts.Keys.Any((FabricationRecipe.RequiredItem it) => it.MatchesItem(availableContainedItem)))
							{
								linkedInventory.visualSlots[num].ShowBorderHighlight(GUIStyle.Green, 0.5f, 0.5f, 0.2f);
								break;
							}
						}
					}
				}
			}
			ingredientHighlightTimer = 1f;
		}
		int num3 = 0;
		foreach (KeyValuePair<FabricationRecipe.RequiredItem, int> missingIngredientCount in missingIngredientCounts)
		{
			if (inputContainer.Inventory?.visualSlots == null)
			{
				break;
			}
			FabricationRecipe.RequiredItem requiredItem2 = missingIngredientCount.Key;
			int value = missingIngredientCount.Value;
			for (; num3 < inputContainer.Capacity && inputContainer.Inventory.GetItemAt(num3) != null; num3++)
			{
			}
			if (num3 >= inputContainer.Capacity)
			{
				break;
			}
			if (num3 < inputContainer.Capacity && inputContainer.Inventory.visualSlots[num3].HighlightTimer <= 0f && availableIngredients.Any((KeyValuePair<Identifier, List<Item>> i) => i.Value.Any() && requiredItem2.MatchesItem(i.Value.First())))
			{
				inputContainer.Inventory.visualSlots[num3].ShowBorderHighlight(GUIStyle.Green, 0.5f, 0.5f, 0.2f);
			}
			Rectangle slotRect = inputContainer.Inventory.visualSlots[num3].Rect;
			ItemPrefab firstMatchingPrefab = requiredItem2.FirstMatchingPrefab;
			float num4 = 0f;
			ItemPrefab itemPrefab = (requiredItem2.DefaultItem.IsEmpty ? null : requiredItem2.ItemPrefabs.FirstOrDefault((ItemPrefab p) => p.Identifier == requiredItem2.DefaultItem));
			if (itemPrefab == null && requiredItem2.ItemPrefabs.Multiple())
			{
				float num5 = 0.75f;
				float num6 = (float)Timing.TotalTime * num5;
				int count = (int)(num6 % (float)requiredItem2.ItemPrefabs.Count());
				itemPrefab = requiredItem2.ItemPrefabs.Skip(count).FirstOrDefault();
				num4 = Math.Min(Math.Abs(MathF.Sin(num6 * (float)Math.PI)) * 2f, 1f);
			}
			else
			{
				if (itemPrefab == null)
				{
					itemPrefab = requiredItem2.ItemPrefabs.FirstOrDefault();
				}
				num4 = 1f;
			}
			if (num4 > 0f)
			{
				Sprite sprite = itemPrefab.InventoryIcon ?? itemPrefab.Sprite;
				sprite.Draw(spriteBatch, slotRect.Center.ToVector2(), itemPrefab.InventoryIconColor * 0.3f * num4, 0f, Math.Min((float)slotRect.Width * 0.9f / sprite.size.X, (float)slotRect.Height * 0.9f / sprite.size.Y));
			}
			if (value > 1)
			{
				Vector2 vector = new Vector2(slotRect.Right, slotRect.Bottom);
				string text = "x" + value;
				vector -= GUIStyle.SmallFont.MeasureString(text) + new Vector2(4f, 2f);
				GUIStyle.SmallFont.DrawString(spriteBatch, text, vector + Vector2.One, Color.Black);
				GUIStyle.SmallFont.DrawString(spriteBatch, text, vector, Color.White);
			}
			if (requiredItem2.UseCondition && requiredItem2.MinCondition < 1f)
			{
				DrawConditionBar(spriteBatch, requiredItem2.MinCondition);
			}
			else if (requiredItem2.MaxCondition < 1f)
			{
				DrawConditionBar(spriteBatch, requiredItem2.MaxCondition);
			}
			if (slotRect.Contains(PlayerInput.MousePosition))
			{
				LocalizedString value2 = requiredItem2.OverrideHeader;
				if (requiredItem2.OverrideHeader.IsNullOrEmpty())
				{
					IEnumerable<LocalizedString> itemNameList = (from ip in requiredItem2.ItemPrefabs
						where !ip.HideInMenus
						orderby ip.DefaultPrice?.Price ?? 0
						select ip.Name).Distinct();
					value2 = GetSuitableIngredientText(itemNameList);
				}
				if (requiredItem2.UseCondition && requiredItem2.MinCondition < 1f)
				{
					value2 += (LocalizedString)(" " + (int)Math.Round(requiredItem2.MinCondition * 100f) + "%");
				}
				else if (requiredItem2.MaxCondition < 1f)
				{
					if (requiredItem2.MaxCondition <= 0f)
					{
						value2 += (LocalizedString)(" " + (int)Math.Round(requiredItem2.MaxCondition * 100f) + "%");
					}
					else
					{
						value2 += (LocalizedString)(" 0-" + (int)Math.Round(requiredItem2.MaxCondition * 100f) + "%");
					}
				}
				else if (requiredItem2.MaxCondition <= 0f)
				{
					value2 = TextManager.GetWithVariable("displayname.emptyitem", "[itemname]", value2);
				}
				value2 = $"‖color:{Color.White.ToStringHex()}‖{value2}‖color:end‖";
				if (!requiredItem2.OverrideDescription.IsNullOrEmpty())
				{
					value2 += '\n' + requiredItem2.OverrideDescription;
				}
				else if (!firstMatchingPrefab.Description.IsNullOrEmpty())
				{
					value2 += '\n' + firstMatchingPrefab.Description;
				}
				tooltip = new ToolTip
				{
					TargetElement = slotRect,
					Tooltip = value2
				};
			}
			num3++;
			void DrawConditionBar(SpriteBatch sb, float condition)
			{
				int num7 = GUI.IntScale(4f);
				int num8 = GUI.IntScale(10f);
				GUI.DrawRectangle(spriteBatch, new Rectangle(slotRect.X + num7, slotRect.Bottom - num7 - num8, slotRect.Width - num7 * 2, num8), Color.Black * 0.8f, isFilled: true);
				GUI.DrawRectangle(spriteBatch, new Rectangle(slotRect.X + num7, slotRect.Bottom - num7 - num8, (int)((float)(slotRect.Width - num7 * 2) * condition), num8), GUIStyle.Green * 0.8f, isFilled: true);
			}
		}
	}

	private LocalizedString GetSuitableIngredientText(IEnumerable<LocalizedString> itemNameList)
	{
		int num = itemNameList.Count();
		switch (num)
		{
		case 0:
			return string.Empty;
		case 1:
			return itemNameList.First();
		case 2:
			return TextManager.GetWithVariables("DialogRequiredTreatmentOptionsLast", ("[treatment1]", itemNameList.ElementAt(0)), ("[treatment2]", itemNameList.ElementAt(1)));
		default:
		{
			LocalizedString withVariables = TextManager.GetWithVariables("DialogRequiredTreatmentOptionsFirst", ("[treatment1]", itemNameList.ElementAt(0)), ("[treatment2]", itemNameList.ElementAt(1)));
			bool flag = false;
			int i;
			for (i = 2; i < num - 1; i++)
			{
				if (withVariables.Length > 50)
				{
					flag = true;
					break;
				}
				withVariables = TextManager.GetWithVariables("DialogRequiredTreatmentOptionsFirst", ("[treatment1]", withVariables), ("[treatment2]", itemNameList.ElementAt(i)));
			}
			withVariables = TextManager.GetWithVariables("DialogRequiredTreatmentOptionsLast", ("[treatment1]", withVariables), ("[treatment2]", itemNameList.ElementAt(i)));
			if (flag)
			{
				withVariables += TextManager.Get("ellipsis");
			}
			return withVariables;
		}
		}
	}

	private void DrawOutputOverLay(SpriteBatch spriteBatch, GUICustomComponent overlayComponent)
	{
		overlayComponent.RectTransform.SetAsLastChild();
		FabricationRecipe fabricationRecipe = fabricatedItem ?? selectedItem;
		if (fabricationRecipe != null && outputContainer.Inventory?.visualSlots != null)
		{
			Rectangle rect = outputContainer.Inventory.visualSlots[0].Rect;
			if (fabricatedItem != null)
			{
				float num = Math.Clamp(progressState, 0f, 1f);
				GUI.DrawRectangle(spriteBatch, new Rectangle(rect.X, rect.Y + (int)((float)rect.Height * (1f - num)), rect.Width, (int)((float)rect.Height * num)), GUIStyle.Green * 0.5f, isFilled: true);
			}
			if (outputContainer.Inventory.IsEmpty())
			{
				Sprite sprite = fabricationRecipe.TargetItem.InventoryIcon ?? fabricationRecipe.TargetItem.Sprite;
				Color value = ((sprite == fabricationRecipe.TargetItem.Sprite) ? fabricationRecipe.TargetItem.SpriteColor : fabricationRecipe.TargetItem.InventoryIconColor);
				sprite.Draw(spriteBatch, rect.Center.ToVector2(), Color.Lerp(value, Color.TransparentBlack, 0.5f), 0f, Math.Min((float)rect.Width / sprite.size.X, (float)rect.Height / sprite.size.Y) * 0.9f);
			}
		}
		if (tooltip != null)
		{
			GUIComponent.DrawToolTip(spriteBatch, RichString.Rich(tooltip.Tooltip), tooltip.TargetElement);
			tooltip = null;
		}
	}

	private bool FilterEntities(MapEntityCategory? category, string filter)
	{
		bool flag = availableOnlyTickBox?.Selected ?? false;
		bool flag2 = false;
		foreach (GUIComponent child in itemList.Content.Children)
		{
			FabricationRecipe fabricationRecipe = child.UserData as FabricationRecipe;
			if (fabricationRecipe?.DisplayName == null)
			{
				continue;
			}
			if (fabricationRecipe.HideForNonTraitors)
			{
				Character controlled = Character.Controlled;
				if (controlled == null || !controlled.IsTraitor)
				{
					child.Visible = false;
					continue;
				}
			}
			if (fabricationRecipe.RequiresRecipe)
			{
				if (fabricationRecipe.HideIfNoRecipe)
				{
					bool flag3 = AnyOneHasRecipeForItem(Character.Controlled, fabricationRecipe.TargetItem);
					if (Character.Controlled != null && !flag3)
					{
						child.Visible = false;
						continue;
					}
				}
				else
				{
					SetRecipeTooltip(child, fabricationRecipe);
				}
			}
			child.Visible = (string.IsNullOrWhiteSpace(filter) || fabricationRecipe.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)) && (!category.HasValue || fabricationRecipe.TargetItem.Category.HasFlag(category.Value)) && (!flag || CanBeFabricated(fabricationRecipe, availableIngredients, Character.Controlled));
			if (child.Visible)
			{
				flag2 = true;
			}
		}
		foreach (GUIButton itemCategoryButton in itemCategoryButtons)
		{
			itemCategoryButton.Selected = (MapEntityCategory?)itemCategoryButton.UserData == selectedItemCategory;
		}
		HideEmptyItemListCategories();
		nothingToShowText.Visible = !flag2;
		itemList.UserData = "itemlist";
		return true;
	}

	private void HideEmptyItemListCategories()
	{
		bool flag = false;
		bool flag2 = false;
		foreach (GUIComponent item in itemList.Content.Children.Reverse())
		{
			if (!(item.UserData is FabricationRecipe))
			{
				if (item.Enabled && item.Visible != flag2)
				{
					item.Visible = flag2;
					flag = true;
				}
				flag2 = false;
			}
			else
			{
				flag2 |= item.Visible;
			}
		}
		if ((SortBy)sortByDropdown.SelectedData != SortBy.Category)
		{
			itemList.Content.Children.Where((GUIComponent c) => c.UserData?.GetType() == typeof(MapEntityCategory)).ForEach(delegate(GUIComponent c)
			{
				c.Visible = false;
			});
		}
		if (flag)
		{
			itemList.UpdateScrollBarSize();
			itemList.BarScroll = 0f;
		}
	}

	public bool ClearFilter()
	{
		FilterEntities(selectedItemCategory, "");
		itemList.UpdateScrollBarSize();
		itemList.BarScroll = 0f;
		itemFilterBox.Text = "";
		return true;
	}

	private bool SelectItem(Character user, FabricationRecipe selectedItem, float? overrideRequiredTime = null)
	{
		this.selectedItem = selectedItem;
		displayingForCharacter = user;
		SelectedRecipe selectedRecipe = new SelectedRecipe(user, selectedItem, (!overrideRequiredTime.HasValue) ? ((Option<float>)Option.None) : Option.Some(overrideRequiredTime.Value));
		LastSelectedRecipe = Option.Some(selectedRecipe);
		CreateSelectedItemUI(selectedRecipe);
		return true;
	}

	private void CreateSelectedItemUI(SelectedRecipe recipe)
	{
		SelectedRecipe selectedRecipe = recipe;
		selectedRecipe.Deconstruct(out var User, out var SelectedItem, out var OverrideRequiredTime);
		Character user = User;
		FabricationRecipe fabricationRecipe = SelectedItem;
		Option<float> option = OverrideRequiredTime;
		int num = Math.Max(fabricationRecipe.TargetItem.GetMaxStackSize(outputContainer.Inventory) / fabricationRecipe.Amount, 1);
		if (amountInput != null)
		{
			float barScroll = amountInput.BarScroll;
			amountInput.Range = new Vector2(1f, num);
			amountInput.BarScroll = barScroll;
			amountTextMax.Text = num.ToString();
			GUIScrollBar gUIScrollBar = amountInput;
			bool enabled = (amountTextMax.Enabled = num > 1);
			gUIScrollBar.Enabled = enabled;
			AmountToFabricate = Math.Min((int)amountInput.BarScrollValue, num);
		}
		RefreshActivateButtonText();
		selectedItemFrame.ClearChildren();
		selectedItemReqsFrame.ClearChildren();
		GUILayoutGroup gUILayoutGroup = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.9f), selectedItemFrame.RectTransform, Anchor.Center))
		{
			RelativeSpacing = 0.03f,
			CanBeFocused = true
		};
		GUILayoutGroup gUILayoutGroup2 = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.9f), selectedItemReqsFrame.RectTransform, Anchor.Center))
		{
			RelativeSpacing = 0.03f
		};
		LocalizedString localizedString = GetRecipeNameAndAmount(fabricationRecipe);
		LocalizedString str = localizedString;
		QualityResult fabricatedItemQuality = GetFabricatedItemQuality(fabricationRecipe, user);
		float num2 = fabricationRecipe.Quality ?? fabricatedItemQuality.Quality;
		LocalizedString str2 = string.Empty;
		if (fabricatedItemQuality.HasRandomQualityRollChance)
		{
			float totalPlusOnePercentage = fabricatedItemQuality.TotalPlusOnePercentage;
			float totalPlusTwoPercentage = fabricatedItemQuality.TotalPlusTwoPercentage;
			string text = totalPlusOnePercentage.ToString("F1", CultureInfo.InvariantCulture);
			string text2 = totalPlusTwoPercentage.ToString("F1", CultureInfo.InvariantCulture);
			int num3 = Math.Clamp(fabricatedItemQuality.Quality + 1, 0, 3);
			int num4 = Math.Clamp(fabricatedItemQuality.Quality + 2, 0, 3);
			LocalizedString item = TextManager.Get($"quality{num3}");
			LocalizedString item2 = TextManager.Get($"quality{num4}");
			string tag = ((totalPlusTwoPercentage > 0f && totalPlusOnePercentage > 0f && num3 != num4) ? "meetsbonusrequirementtwice" : "meetsbonusrequirement");
			(string, LocalizedString)[] replacements = new(string, LocalizedString)[4]
			{
				("[chance]", text),
				("[quality]", item),
				("[chance2]", text2),
				("[quality2]", item2)
			};
			if (MathUtils.NearlyEqual(totalPlusOnePercentage, 0f))
			{
				replacements = new(string, LocalizedString)[2]
				{
					("[chance]", text2),
					("[quality]", item2)
				};
			}
			if (num3 == num4)
			{
				LocalizedString item3 = fabricatedItemQuality.PlusOnePercentage.ToString("F1", CultureInfo.InvariantCulture);
				replacements = new(string, LocalizedString)[2]
				{
					("[chance]", item3),
					("[quality]", item)
				};
			}
			if (totalPlusOnePercentage >= 100f)
			{
				num2 = num3;
			}
			if (totalPlusTwoPercentage >= 100f)
			{
				num2 = num4;
			}
			str2 = TextManager.GetWithVariables(tag, replacements);
		}
		if (num2 > 0f || fabricatedItemQuality.HasRandomQualityRollChance)
		{
			str = TextManager.GetWithVariable("itemname.quality" + (int)num2, "[itemname]", localizedString + '\n').Fallback(TextManager.GetWithVariable("itemname.quality3", "[itemname]", localizedString + '\n'));
		}
		GUITextBlock gUITextBlock = new GUITextBlock(new RectTransform(new Vector2(1f, 0f), gUILayoutGroup.RectTransform), RichString.Rich(str), Color.Aqua, GUIStyle.SubHeadingFont, Alignment.TopLeft)
		{
			AutoScaleHorizontal = true
		};
		if (fabricatedItemQuality.HasRandomQualityRollChance)
		{
			GUIFrame gUIFrame = new GUIFrame(new RectTransform(new Vector2(0.4f, 1f), selectedItemFrame.RectTransform, Anchor.TopRight), null);
			GUIImage gUIImage = GameSession.CreateNotificationIcon(gUIFrame);
			gUIImage.ToolTip = RichString.Rich(str2);
			gUIImage.Visible = (gUIImage.CanBeFocused = true);
		}
		outputTopArea.RectTransform.MaxSize = new Point(int.MaxValue, outputInventoryHolder.Rect.Height);
		paddedOutputArea.Recalculate();
		gUITextBlock.Padding = new Vector4(0f, gUITextBlock.Padding.Y, GUI.IntScale(5f), gUITextBlock.Padding.W);
		if (gUITextBlock.TextScale < 0.7f)
		{
			gUITextBlock.AutoScaleHorizontal = false;
			gUITextBlock.TextScale = 0.7f;
			gUITextBlock.Wrap = true;
			gUITextBlock.SetTextPos();
			gUITextBlock.RectTransform.MinSize = new Point(0, (int)(gUITextBlock.TextSize.Y * gUITextBlock.TextScale));
		}
		bool flag2 = base.GuiFrame.Rect.Height > GUI.IntScale(500f);
		if (flag2)
		{
			gUILayoutGroup.ChildAnchor = Anchor.CenterLeft;
		}
		if (!fabricationRecipe.TargetItem.Description.IsNullOrEmpty())
		{
			RichString richString = RichString.Rich(fabricationRecipe.TargetItem.Description);
			GUILayoutGroup gUILayoutGroup3 = (flag2 ? gUILayoutGroup2 : gUILayoutGroup);
			RectTransform rectT = new RectTransform(new Vector2(1f, 0f), gUILayoutGroup3.RectTransform);
			GUIFont smallFont = GUIStyle.SmallFont;
			GUITextBlock gUITextBlock2 = new GUITextBlock(rectT, richString, null, smallFont, Alignment.Left, wrap: true);
			if (!flag2)
			{
				gUITextBlock2.Padding = new Vector4(0f, gUITextBlock2.Padding.Y, gUITextBlock2.Padding.Z, gUITextBlock2.Padding.W);
			}
			while (gUITextBlock2.Rect.Height + gUITextBlock.Rect.Height > gUILayoutGroup3.Rect.Height / 2)
			{
				IReadOnlyList<LocalizedString> readOnlyList = gUITextBlock2.WrappedText.Split('\n');
				if (readOnlyList.Count <= 1)
				{
					break;
				}
				string text3 = string.Join('\n', readOnlyList.Take(readOnlyList.Count - 1));
				if (text3.Length > 4)
				{
					gUITextBlock2.Text = text3.Substring(0, text3.Length - 4) + "...";
				}
				else
				{
					gUITextBlock2.Text = text3 + "...";
				}
				gUITextBlock2.CalculateHeightFromText();
				gUITextBlock2.ToolTip = richString;
			}
			gUITextBlock2.Text.RetrieveValue();
		}
		IEnumerable<Skill> source = Enumerable.Empty<Skill>();
		if (user != null)
		{
			source = fabricationRecipe.RequiredSkills.Where((Skill skill) => (double)user.GetSkillLevel(skill.Identifier) < Math.Round(skill.Level * SkillRequirementMultiplier));
		}
		if (fabricationRecipe.RequiredSkills.Any())
		{
			LocalizedString localizedString2 = "";
			new GUITextBlock(new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform), TextManager.Get("FabricatorRequiredSkills"), source.Any() ? GUIStyle.Red : GUIStyle.Green, GUIStyle.SubHeadingFont)
			{
				AutoScaleHorizontal = true,
				ToolTip = TextManager.Get("fabricatorrequiredskills.tooltip")
			};
			ImmutableArray<Skill>.Enumerator enumerator = fabricationRecipe.RequiredSkills.GetEnumerator();
			while (enumerator.MoveNext())
			{
				Skill current = enumerator.Current;
				localizedString2 += TextManager.Get("SkillName." + current.Identifier) + " " + TextManager.Get("Lvl").ToLower() + " " + Math.Round(current.Level * SkillRequirementMultiplier);
				if (current != fabricationRecipe.RequiredSkills.Last())
				{
					localizedString2 += (LocalizedString)"\n";
				}
			}
			RectTransform rectT2 = new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform);
			RichString text4 = localizedString2;
			GUIFont smallFont = GUIStyle.SmallFont;
			new GUITextBlock(rectT2, text4, null, smallFont);
		}
		float num5 = ((user == null) ? 0f : FabricationDegreeOfSuccess(user, fabricationRecipe.RequiredSkills));
		if (num5 > 0.5f)
		{
			num5 = 1f;
		}
		float outValue;
		float num6 = (option.TryUnwrap(out outValue) ? outValue : ((user == null) ? fabricationRecipe.RequiredTime : GetRequiredTime(fabricationRecipe, user)));
		if ((int)num6 > 0)
		{
			new GUITextBlock(new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform), TextManager.Get("FabricatorRequiredTime"), ToolBox.GradientLerp(num5, GUIStyle.Red, Color.Yellow, GUIStyle.Green), GUIStyle.SubHeadingFont).AutoScaleHorizontal = true;
			RectTransform rectT3 = new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform);
			RichString text5 = ToolBox.SecondsToReadableTime(num6);
			GUIFont smallFont = GUIStyle.SmallFont;
			requiredTimeBlock = new GUITextBlock(rectT3, text5, null, smallFont);
		}
		if (fabricationRecipe.RequiredMoney > 0)
		{
			new GUITextBlock(new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform), TextManager.Get("subeditor.price"), ToolBox.GradientLerp(num5, GUIStyle.Red, Color.Yellow, GUIStyle.Green), GUIStyle.SubHeadingFont).AutoScaleHorizontal = true;
			RectTransform rectT4 = new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform);
			RichString text6 = TextManager.FormatCurrency(this.SelectedItem.RequiredMoney);
			GUIFont smallFont = GUIStyle.SmallFont;
			new GUITextBlock(rectT4, text6, null, smallFont);
		}
		if (fabricationRecipe.RequiresRecipe && !AnyOneHasRecipeForItem(Character.Controlled, fabricationRecipe.TargetItem))
		{
			new GUITextBlock(new RectTransform(new Vector2(1f, 0f), gUILayoutGroup2.RectTransform), TextManager.Get("fabricatorrequiresrecipe"), GUIStyle.Red, GUIStyle.SubHeadingFont).AutoScaleHorizontal = true;
		}
	}

	public void HighlightRecipe(string identifier, Color color)
	{
		foreach (GUIComponent child2 in itemList.Content.Children)
		{
			FabricationRecipe fabricationRecipe = child2.UserData as FabricationRecipe;
			if (fabricationRecipe?.DisplayName == null || !(fabricationRecipe.TargetItem.Identifier == identifier))
			{
				continue;
			}
			if (child2.FlashTimer > 0f)
			{
				break;
			}
			child2.Flash(color);
			for (int i = 0; i < child2.CountChildren; i++)
			{
				GUIComponent child = child2.GetChild(i);
				if (!(child is GUITextBlock))
				{
					child.Flash(color);
				}
			}
			break;
		}
	}

	private bool StartButtonClicked(GUIButton button, object obj)
	{
		if (selectedItem == null)
		{
			return false;
		}
		if (fabricatedItem == null && !outputContainer.Inventory.CanProbablyBePut(selectedItem.TargetItem, selectedItem.OutCondition * selectedItem.TargetItem.Health))
		{
			outputSlot.Flash(GUIStyle.Red);
			return false;
		}
		amountRemaining = AmountToFabricate;
		if (GameMain.Client != null)
		{
			pendingFabricatedItem = ((fabricatedItem != null) ? null : selectedItem);
			item.CreateClientEvent(this);
		}
		else if (fabricatedItem == null)
		{
			StartFabricating(selectedItem, Character.Controlled);
		}
		else
		{
			CancelFabricating(Character.Controlled);
		}
		return true;
	}

	public override void UpdateHUDComponentSpecific(Character character, float deltaTime, Camera cam)
	{
		activateButton.Enabled = false;
		inSufficientPowerWarning.Visible = IsActive && !hasPower;
		ingredientHighlightTimer -= deltaTime;
		if (!IsActive)
		{
			if (outputContainer != null && outputContainer.Inventory.AllItems.Any())
			{
				VisualSlot[] visualSlots = outputContainer.Inventory.visualSlots;
				if (visualSlots != null && visualSlots.Any() && visualSlots[0].HighlightTimer <= 0f)
				{
					visualSlots[0].ShowBorderHighlight(GUIStyle.Green, 0.5f, 0.5f);
				}
			}
			if (selectedItem != null && displayingForCharacter != character)
			{
				SelectItem(character, selectedItem);
			}
			if (refreshIngredientsTimer <= 0f)
			{
				RefreshAvailableIngredients();
				refreshIngredientsTimer = 1f;
			}
			refreshIngredientsTimer -= deltaTime;
		}
		if (character == null)
		{
			return;
		}
		foreach (GUIComponent child3 in itemList.Content.Children)
		{
			if (child3.UserData is FabricationRecipe fabricationRecipe && (fabricationRecipe == selectedItem || (child3.Rect.Y <= itemList.Rect.Bottom && child3.Rect.Bottom >= itemList.Rect.Y)))
			{
				bool flag = CanBeFabricated(fabricationRecipe, availableIngredients, character);
				if (fabricationRecipe == selectedItem)
				{
					activateButton.Enabled = flag;
				}
				bool flag2 = FabricationDegreeOfSuccess(character, fabricationRecipe.RequiredSkills) >= 0.5f;
				Color color = (MissingRequiredRecipe(fabricationRecipe, character) ? GUIStyle.Red : (flag2 ? GUIStyle.TextColorNormal : GUIStyle.Orange));
				GUILayoutGroup child = child3.GetChild<GUILayoutGroup>();
				child.GetChild<GUITextBlock>().TextColor = color * (flag ? 1f : 0.5f);
				GUIImage child2 = child.GetChild<GUIImage>();
				Color color2 = ((child2.Sprite == fabricationRecipe.TargetItem.Sprite) ? fabricationRecipe.TargetItem.SpriteColor : fabricationRecipe.TargetItem.InventoryIconColor);
				child.GetChild<GUIImage>().Color = color2 * (flag ? 1f : 0.5f);
				GUIComponent gUIComponent = child3.FindChild("FabricationLimitReachedText");
				gUIComponent.Visible = !flag && fabricationLimits.TryGetValue(fabricationRecipe.RecipeHash, out var value) && value <= 0;
			}
		}
	}

	public override void OnPlayerSkillsChanged()
	{
		RefreshSelectedItem();
	}

	public void RefreshSelectedItem()
	{
		if (LastSelectedRecipe.TryUnwrap(out var outValue))
		{
			CreateSelectedItemUI(outValue);
		}
	}

	public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
	{
		uint val = pendingFabricatedItem?.RecipeHash ?? 0;
		msg.WriteUInt32(val);
		msg.WriteRangedInteger(AmountToFabricate, 1, 99);
	}

	public void ClientEventRead(IReadMessage msg, float sendingTime)
	{
		FabricatorState fabricatorState = (FabricatorState)msg.ReadByte();
		int num = msg.ReadRangedInteger(0, 99);
		int num2 = msg.ReadRangedInteger(0, 99);
		float num3 = msg.ReadSingle();
		uint num4 = msg.ReadUInt32();
		ushort iD = msg.ReadUInt16();
		Character character = Entity.FindEntityByID(iD) as Character;
		ushort num5 = msg.ReadUInt16();
		for (int i = 0; i < num5; i++)
		{
			fabricationLimits[msg.ReadUInt32()] = 0;
		}
		State = fabricatorState;
		if ((character != null && character != Character.Controlled) || State != FabricatorState.Stopped)
		{
			amountToFabricate = num;
		}
		amountRemaining = num2;
		if (fabricatorState == FabricatorState.Stopped || num4 == 0)
		{
			CancelFabricating();
		}
		else if (fabricatorState == FabricatorState.Active || fabricatorState == FabricatorState.Paused)
		{
			if ((fabricatedItem != null && fabricatedItem.RecipeHash == num4) || num4 == 0)
			{
				return;
			}
			SelectItem(character, fabricationRecipes[num4]);
			StartFabricating(fabricationRecipes[num4], character);
		}
		timeUntilReady = num3;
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
		OnItemLoadedProjSpecific();
	}

	private void OnItemLoadedProjSpecific()
	{
		CreateGUI();
		InitInventoryUIs();
	}

	public override bool Select(Character character)
	{
		SelectProjSpecific(character);
		return base.Select(character);
	}

	private void SelectProjSpecific(Character character)
	{
		if (character == Character.Controlled)
		{
			List<GUIComponent> list = itemList.Content.Children.Where((GUIComponent c) => !(c.UserData is FabricationRecipe)).ToList();
			list.ForEach(delegate(GUIComponent i)
			{
				i.Visible = false;
			});
			SortItems(character);
			FilterEntities(selectedItemCategory, itemFilterBox?.Text ?? string.Empty);
			HideEmptyItemListCategories();
		}
	}

	public override bool Pick(Character picker)
	{
		return picker != null;
	}

	public void RemoveFabricationRecipes(IEnumerable<Identifier> allowedIdentifiers)
	{
		fabricationRecipes = fabricationRecipes.Where((KeyValuePair<uint, FabricationRecipe> kvp) => allowedIdentifiers.Contains(kvp.Value.TargetItemPrefabIdentifier)).ToImmutableDictionary();
		CreateRecipes();
	}

	private void CreateRecipes()
	{
		itemList.Content.RectTransform.ClearChildren();
		foreach (FabricationRecipe value in fabricationRecipes.Values)
		{
			GUIFrame gUIFrame = new GUIFrame(new RectTransform(new Point(itemList.Content.Rect.Width, (int)(40f * GUI.yScale)), itemList.Content.RectTransform), null)
			{
				UserData = value,
				HoverColor = Color.Gold * 0.2f,
				SelectedColor = Color.Gold * 0.5f
			};
			SetRecipeTooltip(gUIFrame, value);
			GUILayoutGroup gUILayoutGroup = new GUILayoutGroup(new RectTransform(Vector2.One, gUIFrame.RectTransform), isHorizontal: true, Anchor.CenterLeft)
			{
				RelativeSpacing = 0.02f
			};
			Sprite sprite = value.TargetItem.InventoryIcon ?? value.TargetItem.Sprite;
			if (sprite != null)
			{
				new GUIImage(new RectTransform(new Point(gUIFrame.Rect.Height, gUIFrame.Rect.Height), gUILayoutGroup.RectTransform), sprite, scaleToFit: true)
				{
					Color = ((sprite == value.TargetItem.Sprite) ? value.TargetItem.SpriteColor : value.TargetItem.InventoryIconColor),
					CanBeFocused = false
				};
			}
			RectTransform rectT = new RectTransform(new Vector2(0.85f, 1f), gUILayoutGroup.RectTransform);
			RichString text = RichString.Rich(GetRecipeNameAndAmount(value));
			GUIFont smallFont = GUIStyle.SmallFont;
			new GUITextBlock(rectT, text, null, smallFont)
			{
				Padding = Vector4.Zero,
				AutoScaleVertical = true,
				CanBeFocused = false
			};
			RectTransform rectT2 = new RectTransform(new Vector2(0.85f, 1f), gUIFrame.RectTransform, Anchor.BottomRight);
			RichString text2 = TextManager.Get(FabricationLimitReachedText);
			smallFont = GUIStyle.SmallFont;
			new GUITextBlock(rectT2, text2, null, smallFont, Alignment.BottomRight)
			{
				UserData = "FabricationLimitReachedText",
				Visible = false
			};
		}
	}

	private void StartFabricating(FabricationRecipe selectedItem, Character user, bool addToServerLog = true)
	{
		if (selectedItem != null && outputContainer.Inventory.CanProbablyBePut(selectedItem.TargetItem, selectedItem.OutCondition * selectedItem.TargetItem.Health))
		{
			IsActive = true;
			this.user = user;
			fabricatedItem = selectedItem;
			RefreshAvailableIngredients();
			itemList.Enabled = false;
			if (amountInput != null)
			{
				amountInput.Enabled = false;
			}
			RefreshActivateButtonText();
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
		}
	}

	private void CancelFabricating(Character user = null)
	{
		IsActive = false;
		this.user = null;
		currPowerConsumption = 0f;
		progressState = 0f;
		timeUntilReady = 0f;
		UpdateRequiredTimeProjSpecific();
		inputContainer.Inventory.Locked = false;
		outputContainer.Inventory.Locked = false;
		NetworkMember networkMember = GameMain.NetworkMember;
		if (networkMember == null || networkMember.IsServer)
		{
			State = FabricatorState.Stopped;
		}
		if (fabricatedItem != null)
		{
			itemList.Enabled = true;
			if (amountInput != null)
			{
				amountInput.Enabled = amountTextMax.Enabled;
			}
			RefreshActivateButtonText();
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
		UpdateRequiredTimeProjSpecific();
		if (timeUntilReady <= 0f)
		{
			Fabricate();
		}
	}

	private Client GetUsingClient()
	{
		return null;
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
			MultiPlayerCampaign multiPlayerCampaign = GameMain.GameSession?.GameMode as MultiPlayerCampaign;
			if (multiPlayerCampaign == null && GameMain.GameSession?.GameMode is CampaignMode campaignMode)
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
		FabricationRecipe fabricableItem = fabricatedItem;
		Character character = user;
		CancelFabricating();
		amountRemaining--;
		if (amountRemaining > 0 && CanBeFabricated(fabricableItem, availableIngredients, character))
		{
			StartFabricating(fabricableItem, character, addToServerLog: false);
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

	private void UpdateRequiredTimeProjSpecific()
	{
		if (requiredTimeBlock != null)
		{
			requiredTimeBlock.Text = ToolBox.SecondsToReadableTime((timeUntilReady > 0f) ? timeUntilReady : requiredTime);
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
		Character controlled = user;
		if (controlled == null)
		{
			controlled = Character.Controlled;
		}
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
			if (component != null && (controlled == null || component.HasRequiredItems(controlled, addMessage: false)))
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
		if (controlled?.Inventory != null && controlled.SelectedItem == base.item)
		{
			list.AddRange(controlled.Inventory.AllItems);
			linkedInventories.Add(controlled.Inventory);
		}
		foreach (Character character in Character.CharacterList)
		{
			if (character.SelectedItem != null && character.Inventory != null && linkedInventories.Contains(character.SelectedItem.OwnInventory) && !linkedInventories.Contains(character.Inventory))
			{
				list.AddRange(character.Inventory.AllItems);
				linkedInventories.Add(character.Inventory);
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
				SelectItem(null, fabricationRecipe, savedRequiredTime);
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
