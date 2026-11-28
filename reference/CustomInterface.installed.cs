using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace Barotrauma.Items.Components;

internal class CustomInterface : ItemComponent, IClientSerializable, INetSerializable, IServerSerializable
{
	private readonly struct EventData : IEventData
	{
		public readonly CustomInterfaceElement BtnElement;

		public EventData(CustomInterfaceElement btnElement)
		{
			BtnElement = btnElement;
		}
	}

	private class CustomInterfaceElement : ISerializableEntity
	{
		public enum InputTypeOption
		{
			Number,
			Text,
			Button,
			TickBox
		}

		public bool ContinuousSignal;

		public bool State;

		public string ConnectionName;

		public Connection Connection;

		public const string DefaultNumberInputMin = "0";

		public const string DefaultNumberInputMax = "99";

		public const string DefaultNumberInputStep = "1";

		public const int DefaultNumberInputDecimalPlaces = 0;

		public float GetValueTimer;

		public List<StatusEffect> StatusEffects = new List<StatusEffect>();

		[Serialize("", IsPropertySaveable.No, "The text displayed on this button/tickbox.", "Label.", false)]
		[Editable]
		public string Label { get; set; }

		[Serialize("1", IsPropertySaveable.No, "The signal sent out when this button is pressed or this tickbox checked.", "", false)]
		[Editable]
		public string Signal { get; set; }

		public Identifier PropertyName { get; }

		public Identifier TargetItemComponent { get; }

		public bool TargetOnlyParentProperty { get; }

		public string NumberInputMin { get; }

		public string NumberInputMax { get; }

		public string NumberInputStep { get; }

		public int NumberInputDecimalPlaces { get; }

		public int MaxTextLength { get; }

		public InputTypeOption InputType { get; }

		public NumberType? NumberType { get; }

		public bool HasPropertyName { get; }

		public bool ShouldSetProperty { get; set; }

		public float GetValueInterval { get; set; } = -1f;

		public string Name => "CustomInterfaceElement";

		public Dictionary<Identifier, SerializableProperty> SerializableProperties { get; set; }

		public CustomInterfaceElement(Item item, ContentXElement element, CustomInterface parent, InputTypeOption inputType)
		{
			Label = element.GetAttributeString("text", "");
			ConnectionName = element.GetAttributeString("connection", "");
			PropertyName = element.GetAttributeIdentifier("propertyname", Identifier.Empty);
			TargetItemComponent = element.GetAttributeIdentifier("targetitemcomponent", Identifier.Empty);
			TargetOnlyParentProperty = element.GetAttributeBool("targetonlyparentproperty", def: false);
			NumberInputMin = element.GetAttributeString("min", "0");
			NumberInputMax = element.GetAttributeString("max", "99");
			NumberInputStep = element.GetAttributeString("step", "1");
			NumberInputDecimalPlaces = element.GetAttributeInt("decimalplaces", 0);
			MaxTextLength = element.GetAttributeInt("maxtextlength", int.MaxValue);
			GetValueInterval = element.GetAttributeFloat("GetValueInterval", -1f);
			InputType = inputType;
			HasPropertyName = !PropertyName.IsEmpty;
			if (HasPropertyName && inputType == InputTypeOption.Number)
			{
				switch (element.GetAttributeString("numbertype", string.Empty))
				{
				case "f":
				case "float":
					NumberType = Barotrauma.NumberType.Float;
					break;
				default:
					NumberType = Barotrauma.NumberType.Int;
					break;
				}
			}
			XAttribute attribute = element.GetAttribute("signal");
			if (attribute != null)
			{
				Signal = attribute.Value;
				ShouldSetProperty = HasPropertyName;
			}
			else if (HasPropertyName && parent != null)
			{
				parent.SetSignalToPropertyValue(this);
			}
			else
			{
				Signal = "1";
			}
			foreach (ContentXElement item2 in element.Elements())
			{
				if (item2.Name.ToString().Equals("statuseffect", StringComparison.OrdinalIgnoreCase))
				{
					StatusEffects.Add(StatusEffect.Load(item2, "custom interface element (label " + Label + ")"));
				}
			}
		}
	}

	private readonly List<GUIComponent> uiElements = new List<GUIComponent>();

	private GUILayoutGroup uiElementContainer;

	private bool suppressNetworkEvents;

	private GUIComponent insufficientPowerWarning;

	private string[] labels;

	private string[] signals;

	private bool[] elementStates;

	private readonly List<CustomInterfaceElement> customInterfaceElementList = new List<CustomInterfaceElement>();

	private Point ElementMaxSize => new Point(uiElementContainer.Rect.Width, (int)(65f * GUI.yScale));

	public override bool RecreateGUIOnResolutionChange => true;

	[Serialize("", IsPropertySaveable.Yes, "The texts displayed on the buttons/tickboxes, separated by commas.", "", true)]
	public string Labels
	{
		get
		{
			return string.Join(",", labels);
		}
		set
		{
			if (value != null && customInterfaceElementList.Count > 0)
			{
				string[] newLabels = ((value == "") ? Array.Empty<string>() : value.Split(','));
				UpdateLabels(newLabels);
			}
		}
	}

	[Serialize("", IsPropertySaveable.Yes, "The signals sent when the buttons are pressed or the tickboxes checked, separated by commas.", "", true)]
	public string Signals
	{
		get
		{
			if (signals != null)
			{
				return string.Join(";", signals);
			}
			return string.Empty;
		}
		set
		{
			if (value != null && customInterfaceElementList.Count > 0)
			{
				string[] newSignals = ((value == "") ? Array.Empty<string>() : value.Split(';'));
				UpdateSignals(newSignals);
			}
		}
	}

	[Serialize("", IsPropertySaveable.Yes, "", "", true)]
	public string ElementStates
	{
		get
		{
			if (elementStates != null)
			{
				return string.Join(",", elementStates);
			}
			return string.Empty;
		}
		set
		{
			if (value == null || customInterfaceElementList.Count <= 0)
			{
				return;
			}
			string[] array = ((value == "") ? Array.Empty<string>() : value.Split(','));
			for (int i = 0; i < customInterfaceElementList.Count && i < array.Length; i++)
			{
				if (bool.TryParse(array[i], out var result))
				{
					customInterfaceElementList[i].State = result;
					if (uiElements != null && i < uiElements.Count && uiElements[i] is GUITickBox gUITickBox)
					{
						gUITickBox.Selected = result;
					}
				}
			}
		}
	}

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	public bool ShowInsufficientPowerWarning { get; set; }

	protected override void CreateGUI()
	{
		uiElements.Clear();
		IEnumerable<CustomInterfaceElement> enumerable = customInterfaceElementList.Where((CustomInterfaceElement ciElement) => !string.IsNullOrEmpty(ciElement.Label));
		uiElementContainer = new GUILayoutGroup(new RectTransform(base.GuiFrame.Rect.Size - GUIStyle.ItemFrameMargin, base.GuiFrame.RectTransform, Anchor.Center)
		{
			AbsoluteOffset = GUIStyle.ItemFrameOffset
		}, isHorizontal: false, (customInterfaceElementList.Count > 1) ? Anchor.TopCenter : Anchor.Center)
		{
			RelativeSpacing = 0.05f,
			Stretch = (enumerable.Count() > 2)
		};
		float y = Math.Min(1f / (float)enumerable.Count(), 1f);
		foreach (CustomInterfaceElement item in enumerable)
		{
			CustomInterfaceElement.InputTypeOption inputType = item.InputType;
			if ((uint)inputType <= 1u)
			{
				GUILayoutGroup gUILayoutGroup = new GUILayoutGroup(new RectTransform(new Vector2(1f, y), uiElementContainer.RectTransform), isHorizontal: true)
				{
					RelativeSpacing = 0.02f,
					UserData = item
				};
				new GUITextBlock(new RectTransform(new Vector2(0.5f, 1f), gUILayoutGroup.RectTransform), TextManager.Get(item.Label).Fallback(item.Label));
				if (item.InputType == CustomInterfaceElement.InputTypeOption.Text)
				{
					GUITextBox textBox = new GUITextBox(new RectTransform(new Vector2(0.5f, 1f), gUILayoutGroup.RectTransform), item.Signal, null, null, Alignment.Left, wrap: false, "GUITextBoxNoIcon")
					{
						OverflowClip = true,
						UserData = item,
						MaxTextLength = item.MaxTextLength
					};
					RectTransform rectTransform = textBox.RectTransform;
					Point minSize = (textBox.Frame.RectTransform.MinSize = new Point(0, 0));
					rectTransform.MinSize = minSize;
					RectTransform rectTransform2 = textBox.RectTransform;
					minSize = (textBox.Frame.RectTransform.MaxSize = new Point(int.MaxValue, int.MaxValue));
					rectTransform2.MaxSize = minSize;
					textBox.OnDeselected += delegate(GUITextBox tb, Keys key)
					{
						if (GameMain.Client == null)
						{
							TextChanged(tb.UserData as CustomInterfaceElement, textBox.Text);
						}
						else
						{
							CreateClientEventWithCorrectionDelay();
						}
					};
					GUITextBox gUITextBox = textBox;
					gUITextBox.OnEnterPressed = (GUITextBox.OnEnterHandler)Delegate.Combine(gUITextBox.OnEnterPressed, (GUITextBox.OnEnterHandler)delegate(GUITextBox tb, string text2)
					{
						tb.Deselect();
						return true;
					});
					uiElements.Add(textBox);
					continue;
				}
				GUINumberInput gUINumberInput = null;
				if (item.NumberType == NumberType.Float)
				{
					TryParseFloatInvariantCulture(item.Signal, out var f);
					TryParseFloatInvariantCulture(item.NumberInputMin, out var f2);
					TryParseFloatInvariantCulture(item.NumberInputMax, out var f3);
					TryParseFloatInvariantCulture(item.NumberInputStep, out var f4);
					gUINumberInput = new GUINumberInput(new RectTransform(new Vector2(0.5f, 1f), gUILayoutGroup.RectTransform), NumberType.Float)
					{
						UserData = item,
						MinValueFloat = f2,
						MaxValueFloat = f3,
						FloatValue = Math.Clamp(f, f2, f3),
						DecimalsToDisplay = item.NumberInputDecimalPlaces,
						ValueStep = f4,
						OnValueChanged = delegate(GUINumberInput ni)
						{
							ValueChanged(ni.UserData as CustomInterfaceElement, ni.FloatValue);
							if (!suppressNetworkEvents && GameMain.Client != null)
							{
								CreateClientEventWithCorrectionDelay();
							}
						}
					};
				}
				else if (item.NumberType == NumberType.Int)
				{
					int.TryParse(item.Signal, out var result);
					int.TryParse(item.NumberInputMin, out var result2);
					int.TryParse(item.NumberInputMax, out var result3);
					TryParseFloatInvariantCulture(item.NumberInputStep, out var f5);
					gUINumberInput = new GUINumberInput(new RectTransform(new Vector2(0.5f, 1f), gUILayoutGroup.RectTransform), NumberType.Int)
					{
						UserData = item,
						MinValueInt = result2,
						MaxValueInt = result3,
						IntValue = Math.Clamp(result, result2, result3),
						ValueStep = f5,
						OnValueChanged = delegate(GUINumberInput ni)
						{
							ValueChanged(ni.UserData as CustomInterfaceElement, ni.IntValue);
							if (!suppressNetworkEvents && GameMain.Client != null)
							{
								CreateClientEventWithCorrectionDelay();
							}
						}
					};
				}
				else
				{
					string msg = "Error creating a CustomInterface component: unexpected NumberType \"" + (item.NumberType.HasValue ? item.NumberType.Value.ToString() : "none") + "\"";
					ContentPackage contentPackage = base.item.Prefab.ContentPackage;
					DebugConsole.LogError(msg, null, contentPackage);
				}
				if (gUINumberInput != null)
				{
					RectTransform rectTransform3 = gUINumberInput.RectTransform;
					Point minSize = (gUINumberInput.LayoutGroup.RectTransform.MinSize = new Point(0, 0));
					rectTransform3.MinSize = minSize;
					RectTransform rectTransform4 = gUINumberInput.RectTransform;
					minSize = (gUINumberInput.LayoutGroup.RectTransform.MaxSize = new Point(int.MaxValue, int.MaxValue));
					rectTransform4.MaxSize = minSize;
					uiElements.Add(gUINumberInput);
				}
			}
			else if (item.InputType == CustomInterfaceElement.InputTypeOption.TickBox)
			{
				GUITickBox gUITickBox = new GUITickBox(new RectTransform(new Vector2(1f, y), uiElementContainer.RectTransform)
				{
					MaxSize = ElementMaxSize
				}, TextManager.Get(item.Label).Fallback(item.Label))
				{
					UserData = item
				};
				gUITickBox.OnSelected = (GUITickBox.OnSelectedHandler)Delegate.Combine(gUITickBox.OnSelected, (GUITickBox.OnSelectedHandler)delegate(GUITickBox tBox)
				{
					TickBoxToggled(tBox.UserData as CustomInterfaceElement, tBox.Selected);
					if (!suppressNetworkEvents && GameMain.Client != null)
					{
						CreateClientEventWithCorrectionDelay();
					}
					return true;
				});
				gUITickBox.RectTransform.MinSize = new Point(0, 0);
				gUITickBox.RectTransform.MaxSize = new Point(int.MaxValue, int.MaxValue);
				uiElements.Add(gUITickBox);
			}
			else
			{
				if (item.InputType != CustomInterfaceElement.InputTypeOption.Button)
				{
					continue;
				}
				GUIButton gUIButton = new GUIButton(new RectTransform(new Vector2(1f, y), uiElementContainer.RectTransform), TextManager.Get(item.Label).Fallback(item.Label), Alignment.Center, "DeviceButton")
				{
					UserData = item
				};
				gUIButton.OnClicked = (GUIButton.OnClickedHandler)Delegate.Combine(gUIButton.OnClicked, (GUIButton.OnClickedHandler)delegate(GUIButton _, object userdata)
				{
					CustomInterfaceElement btnElement = userdata as CustomInterfaceElement;
					if (GameMain.Client == null)
					{
						ButtonClicked(btnElement);
					}
					else if (!suppressNetworkEvents && GameMain.Client != null)
					{
						base.item.CreateClientEvent(this, new EventData(btnElement));
					}
					return true;
				});
				RectTransform rectTransform5 = gUIButton.RectTransform;
				Point minSize = (gUIButton.Frame.RectTransform.MinSize = new Point(0, 0));
				rectTransform5.MinSize = minSize;
				RectTransform rectTransform6 = gUIButton.RectTransform;
				minSize = (gUIButton.Frame.RectTransform.MaxSize = ElementMaxSize);
				rectTransform6.MaxSize = minSize;
				uiElements.Add(gUIButton);
			}
		}
		if (ShowInsufficientPowerWarning)
		{
			RectTransform rectT = new RectTransform(new Vector2(1f, 0.1f), base.GuiFrame.RectTransform, Anchor.BottomCenter, Pivot.TopCenter)
			{
				MinSize = new Point(0, GUI.IntScale(30f))
			};
			RichString text = TextManager.Get("SteeringNoPowerTip");
			GUIFont font = GUIStyle.Font;
			insufficientPowerWarning = new GUITextBlock(rectT, text, null, font, Alignment.Center, wrap: true, "GUIToolTip")
			{
				AutoScaleHorizontal = true,
				Visible = false
			};
		}
		void CreateClientEventWithCorrectionDelay()
		{
			base.item.CreateClientEvent(this);
			correctionTimer = 1f;
		}
	}

	public override void CreateEditingHUD(SerializableEntityEditor editor)
	{
		base.CreateEditingHUD(editor);
		if (customInterfaceElementList.Count > 0)
		{
			PropertyDescriptorCollection properties = TypeDescriptor.GetProperties(customInterfaceElementList[0]);
			PropertyDescriptor property = properties.Find("Label", ignoreCase: false);
			PropertyDescriptor property2 = properties.Find("Signal", ignoreCase: false);
			for (int i = 0; i < customInterfaceElementList.Count; i++)
			{
				editor.CreateStringField(customInterfaceElementList[i], new SerializableProperty(property), customInterfaceElementList[i].Label, "Label #" + (i + 1), "");
				editor.CreateStringField(customInterfaceElementList[i], new SerializableProperty(property2), customInterfaceElementList[i].Signal, "Signal #" + (i + 1), "");
			}
		}
	}

	public void HighlightElement(int index, Color color, float duration, float pulsateAmount = 0f)
	{
		if (index < 0 || index >= uiElements.Count)
		{
			return;
		}
		uiElements[index].Flash(color, duration);
		if (pulsateAmount > 0f)
		{
			if (uiElements[index] is GUIButton gUIButton)
			{
				gUIButton.Frame.Pulsate(Vector2.One, Vector2.One * (1f + pulsateAmount), duration);
				gUIButton.Frame.RectTransform.SetPosition(Anchor.Center);
			}
			else
			{
				uiElements[index].Pulsate(Vector2.One, Vector2.One * (1f + pulsateAmount), duration);
			}
		}
	}

	public override void UpdateHUDComponentSpecific(Character character, float deltaTime, Camera cam)
	{
		bool flag = false;
		int num = 0;
		foreach (GUIComponent uiElement in uiElements)
		{
			if (!(uiElement.UserData is CustomInterfaceElement customInterfaceElement))
			{
				continue;
			}
			bool flag2 = Screen.Selected == GameMain.SubEditorScreen || customInterfaceElement.StatusEffects.Any() || customInterfaceElement.HasPropertyName || (customInterfaceElement.Connection != null && customInterfaceElement.Connection.Wires.Count > 0);
			if (flag2)
			{
				num++;
				if (customInterfaceElement.GetValueInterval > 0f && correctionTimer <= 0f)
				{
					customInterfaceElement.GetValueTimer -= deltaTime;
					if (customInterfaceElement.GetValueTimer <= 0f)
					{
						SetSignalToPropertyValue(customInterfaceElement);
						UpdateSignalProjSpecific(uiElement);
						customInterfaceElement.GetValueTimer = customInterfaceElement.GetValueInterval;
					}
				}
			}
			if (uiElement.Visible != flag2)
			{
				uiElement.Visible = flag2;
				uiElement.IgnoreLayoutGroups = !uiElement.Visible;
				flag = true;
			}
		}
		if (flag)
		{
			uiElementContainer.Stretch = num > 2;
			uiElementContainer.ChildAnchor = ((num > 1) ? Anchor.TopCenter : Anchor.Center);
			float y = Math.Min(1f / (float)num, 1f);
			foreach (GUIComponent uiElement2 in uiElements)
			{
				uiElement2.RectTransform.RelativeSize = new Vector2(1f, y);
			}
			base.GuiFrame.Visible = num > 0;
			uiElementContainer.Recalculate();
		}
		if (insufficientPowerWarning != null)
		{
			insufficientPowerWarning.Visible = item.GetComponents<Powered>().Any((Powered p) => p.PowerConsumption > 0f && p.Voltage < p.MinVoltage);
		}
	}

	private void UpdateSignalProjSpecific(GUIComponent uiElement)
	{
		if (!(uiElement.UserData is CustomInterfaceElement customInterfaceElement))
		{
			return;
		}
		suppressNetworkEvents = true;
		string signal = customInterfaceElement.Signal;
		if (uiElement is GUITextBox gUITextBox)
		{
			Screen selected = Screen.Selected;
			gUITextBox.Text = ((selected != null && selected.IsEditor) ? signal : TextManager.Get(signal).Fallback(signal).Value);
		}
		else if (uiElement is GUINumberInput gUINumberInput)
		{
			if (gUINumberInput.InputType == NumberType.Int)
			{
				float result2;
				if (int.TryParse(signal, out var result))
				{
					gUINumberInput.IntValue = result;
				}
				else if (float.TryParse(signal, out result2))
				{
					gUINumberInput.IntValue = (int)MathF.Round(result2);
				}
			}
		}
		else if (uiElement is GUITickBox gUITickBox)
		{
			gUITickBox.Selected = signal.Equals("true", StringComparison.OrdinalIgnoreCase);
		}
		suppressNetworkEvents = false;
	}

	public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
	{
		for (int i = 0; i < customInterfaceElementList.Count; i++)
		{
			CustomInterfaceElement customInterfaceElement = customInterfaceElementList[i];
			switch (customInterfaceElement.InputType)
			{
			case CustomInterfaceElement.InputTypeOption.Number:
				switch (customInterfaceElement.NumberType)
				{
				case NumberType.Float:
					msg.WriteString(((GUINumberInput)uiElements[i]).FloatValue.ToString());
					break;
				default:
					msg.WriteString(((GUINumberInput)uiElements[i]).IntValue.ToString());
					break;
				}
				break;
			case CustomInterfaceElement.InputTypeOption.Text:
				msg.WriteString(((GUITextBox)uiElements[i]).Text);
				break;
			case CustomInterfaceElement.InputTypeOption.TickBox:
				msg.WriteBoolean(((GUITickBox)uiElements[i]).Selected);
				break;
			case CustomInterfaceElement.InputTypeOption.Button:
				msg.WriteBoolean(extraData is Item.ComponentStateEventData && ((Item.ComponentStateEventData)(object)extraData).ComponentData is EventData eventData && eventData.BtnElement == customInterfaceElementList[i]);
				break;
			}
		}
	}

	public void ClientEventRead(IReadMessage msg, float sendingTime)
	{
		int bitPosition = msg.BitPosition;
		suppressNetworkEvents = true;
		try
		{
			string[] array = new string[customInterfaceElementList.Count];
			bool[] array2 = new bool[customInterfaceElementList.Count];
			for (int i = 0; i < customInterfaceElementList.Count; i++)
			{
				CustomInterfaceElement customInterfaceElement = customInterfaceElementList[i];
				switch (customInterfaceElement.InputType)
				{
				case CustomInterfaceElement.InputTypeOption.Number:
				case CustomInterfaceElement.InputTypeOption.Text:
					array[i] = msg.ReadString();
					break;
				case CustomInterfaceElement.InputTypeOption.Button:
				case CustomInterfaceElement.InputTypeOption.TickBox:
					array2[i] = msg.ReadBoolean();
					break;
				}
			}
			if (correctionTimer > 0f)
			{
				int numberOfBits = msg.BitPosition - bitPosition;
				msg.BitPosition = bitPosition;
				StartDelayedCorrection(msg.ExtractBits(numberOfBits), sendingTime);
				return;
			}
			for (int j = 0; j < customInterfaceElementList.Count; j++)
			{
				CustomInterfaceElement customInterfaceElement2 = customInterfaceElementList[j];
				switch (customInterfaceElement2.InputType)
				{
				case CustomInterfaceElement.InputTypeOption.Number:
					switch (customInterfaceElement2.NumberType)
					{
					case NumberType.Int:
					{
						if (int.TryParse(array[j], out var result))
						{
							ValueChanged(customInterfaceElement2, result);
						}
						break;
					}
					case NumberType.Float:
					{
						if (TryParseFloatInvariantCulture(array[j], out var f))
						{
							ValueChanged(customInterfaceElement2, f);
						}
						break;
					}
					}
					break;
				case CustomInterfaceElement.InputTypeOption.Text:
					TextChanged(customInterfaceElement2, array[j]);
					break;
				case CustomInterfaceElement.InputTypeOption.TickBox:
				{
					bool flag = array2[j];
					((GUITickBox)uiElements[j]).Selected = flag;
					TickBoxToggled(customInterfaceElement2, flag);
					break;
				}
				case CustomInterfaceElement.InputTypeOption.Button:
					if (array2[j])
					{
						ButtonClicked(customInterfaceElement2);
					}
					break;
				}
			}
			UpdateSignalsProjSpecific();
		}
		finally
		{
			suppressNetworkEvents = false;
		}
	}

	public CustomInterface(Item item, ContentXElement element)
		: base(item, element)
	{
		foreach (ContentXElement item2 in element.Elements())
		{
			bool flag = false;
			CustomInterfaceElement.InputTypeOption inputTypeOption = CustomInterfaceElement.InputTypeOption.Number;
			switch (item2.Name.ToString().ToLowerInvariant())
			{
			case "button":
				inputTypeOption = CustomInterfaceElement.InputTypeOption.Button;
				flag = false;
				break;
			case "textbox":
				inputTypeOption = CustomInterfaceElement.InputTypeOption.Text;
				flag = false;
				break;
			case "integerinput":
			case "numberinput":
				inputTypeOption = CustomInterfaceElement.InputTypeOption.Number;
				flag = false;
				break;
			case "tickbox":
				inputTypeOption = CustomInterfaceElement.InputTypeOption.TickBox;
				flag = true;
				break;
			default:
				continue;
			}
			CustomInterfaceElement ciElement = new CustomInterfaceElement(item, item2, this, inputTypeOption)
			{
				ContinuousSignal = item2.GetAttributeBool("ContinuousSignal", flag)
			};
			if (string.IsNullOrEmpty(ciElement.Label))
			{
				ciElement.Label = "Signal out " + customInterfaceElementList.Count((CustomInterfaceElement e) => e.ContinuousSignal == ciElement.ContinuousSignal);
			}
			customInterfaceElementList.Add(ciElement);
			IsActive |= ciElement.ContinuousSignal || ciElement.GetValueInterval > 0f;
		}
		InitProjSpecific();
		Labels = element.GetAttributeString("labels", "");
		Signals = element.GetAttributeString("signals", "");
		ElementStates = element.GetAttributeString("elementstates", "");
	}

	private void UpdateLabels(string[] newLabels)
	{
		labels = new string[customInterfaceElementList.Count];
		for (int i = 0; i < labels.Length; i++)
		{
			labels[i] = ((i < newLabels.Length) ? newLabels[i] : customInterfaceElementList[i].Label);
			customInterfaceElementList[i].Label = labels[i];
		}
		UpdateLabelsProjSpecific();
	}

	private void UpdateSignals(string[] newSignals)
	{
		signals = new string[customInterfaceElementList.Count];
		for (int i = 0; i < customInterfaceElementList.Count; i++)
		{
			CustomInterfaceElement customInterfaceElement = customInterfaceElementList[i];
			if (i < newSignals.Length)
			{
				string text = newSignals[i];
				signals[i] = text;
				customInterfaceElement.ShouldSetProperty = customInterfaceElement.Signal != text;
				customInterfaceElement.Signal = text;
			}
			else
			{
				signals[i] = customInterfaceElement.Signal;
			}
			if (customInterfaceElement.HasPropertyName && customInterfaceElement.ShouldSetProperty)
			{
				SetPropertyValueToSignal(customInterfaceElement);
				customInterfaceElementList[i].ShouldSetProperty = false;
			}
		}
		UpdateSignalsProjSpecific();
	}

	private void SetPropertyValueToSignal(CustomInterfaceElement element)
	{
		if (element.TargetOnlyParentProperty)
		{
			if (base.SerializableProperties.ContainsKey(element.PropertyName))
			{
				base.SerializableProperties[element.PropertyName].TrySetValue(this, element.Signal);
			}
			return;
		}
		foreach (ISerializableEntity allPropertyObject in item.AllPropertyObjects)
		{
			if (allPropertyObject.SerializableProperties.ContainsKey(element.PropertyName) && (element.TargetItemComponent.IsEmpty || !(allPropertyObject.Name != element.TargetItemComponent)))
			{
				allPropertyObject.SerializableProperties[element.PropertyName].TrySetValue(allPropertyObject, element.Signal);
			}
		}
	}

	private void SetSignalToPropertyValue(CustomInterfaceElement element)
	{
		if (element.TargetOnlyParentProperty)
		{
			if (base.SerializableProperties.ContainsKey(element.PropertyName))
			{
				element.Signal = base.SerializableProperties[element.PropertyName].GetValue(this)?.ToString();
			}
			return;
		}
		foreach (ISerializableEntity allPropertyObject in item.AllPropertyObjects)
		{
			if (allPropertyObject.SerializableProperties.ContainsKey(element.PropertyName) && (element.TargetItemComponent.IsEmpty || !(allPropertyObject.Name != element.TargetItemComponent)))
			{
				element.Signal = allPropertyObject.SerializableProperties[element.PropertyName].GetValue(allPropertyObject)?.ToString();
				break;
			}
		}
	}

	public override void OnItemLoaded()
	{
		foreach (CustomInterfaceElement ciElement in customInterfaceElementList)
		{
			ciElement.Connection = item.Connections?.FirstOrDefault((Connection c) => c.Name == ciElement.ConnectionName);
		}
	}

	private void UpdateLabelsProjSpecific()
	{
		for (int i = 0; i < labels.Length && i < uiElements.Count; i++)
		{
			if (uiElements[i] is GUIButton gUIButton)
			{
				gUIButton.Text = CreateLabelText(i);
				gUIButton.TextBlock.Wrap = gUIButton.Text.Contains(' ');
			}
			else if (uiElements[i] is GUITickBox gUITickBox)
			{
				gUITickBox.Text = CreateLabelText(i);
				gUITickBox.TextBlock.Wrap = gUITickBox.Text.Contains(' ');
			}
			else if (uiElements[i] is GUITextBox || uiElements[i] is GUINumberInput)
			{
				GUITextBlock child = uiElements[i].Parent.GetChild<GUITextBlock>();
				child.Text = CreateLabelText(i);
				child.Wrap = child.Text.Contains(' ');
			}
		}
		uiElementContainer.Recalculate();
		List<GUITextBlock> list = new List<GUITextBlock>();
		foreach (GUIComponent child2 in uiElementContainer.Children)
		{
			if (child2 is GUIButton gUIButton2)
			{
				if (gUIButton2.TextBlock.TextSize.Y > (float)gUIButton2.Rect.Height - gUIButton2.TextBlock.Padding.Y - gUIButton2.TextBlock.Padding.W)
				{
					gUIButton2.RectTransform.RelativeSize = new Vector2(gUIButton2.RectTransform.RelativeSize.X, gUIButton2.RectTransform.RelativeSize.Y * 1.5f);
				}
				list.Add(gUIButton2.TextBlock);
			}
			else if (child2 is GUITickBox gUITickBox2)
			{
				list.Add(gUITickBox2.TextBlock);
			}
			else if (child2 is GUILayoutGroup)
			{
				list.Add(child2.GetChild<GUITextBlock>());
			}
		}
		uiElementContainer.Recalculate();
		GUITextBlock.AutoScaleAndNormalize(list);
		LocalizedString CreateLabelText(int elementIndex)
		{
			string label = customInterfaceElementList[elementIndex].Label;
			if (!string.IsNullOrWhiteSpace(label))
			{
				return TextManager.Get(label).Fallback(label);
			}
			return TextManager.GetWithVariable("connection.signaloutx", "[num]", (elementIndex + 1).ToString());
		}
	}

	private void UpdateSignalsProjSpecific()
	{
		if (signals != null)
		{
			for (int i = 0; i < signals.Length && i < uiElements.Count; i++)
			{
				UpdateSignalProjSpecific(uiElements[i]);
			}
		}
	}

	private void InitProjSpecific()
	{
		CreateGUI();
	}

	private void ButtonClicked(CustomInterfaceElement btnElement)
	{
		if (btnElement == null)
		{
			return;
		}
		if (btnElement.Connection != null)
		{
			item.SendSignal(new Signal(btnElement.Signal, 0, null, item), btnElement.Connection);
		}
		foreach (StatusEffect statusEffect in btnElement.StatusEffects)
		{
			item.ApplyStatusEffect(statusEffect, ActionType.OnUse, 1f, item.ParentInventory?.Owner as Character);
		}
	}

	private void TickBoxToggled(CustomInterfaceElement tickBoxElement, bool state)
	{
		if (tickBoxElement != null)
		{
			tickBoxElement.State = state;
			tickBoxElement.Signal = state.ToString();
			if (!tickBoxElement.ContinuousSignal)
			{
				SetPropertyValueToSignal(tickBoxElement);
			}
		}
	}

	private void TextChanged(CustomInterfaceElement textElement, string text)
	{
		if (textElement != null)
		{
			textElement.Signal = text;
			SetPropertyValueToSignal(textElement);
		}
	}

	private void ValueChanged(CustomInterfaceElement numberInputElement, int value)
	{
		if (numberInputElement == null)
		{
			return;
		}
		numberInputElement.Signal = value.ToString();
		SetPropertyValueToSignal(numberInputElement);
		foreach (StatusEffect statusEffect in numberInputElement.StatusEffects)
		{
			item.ApplyStatusEffect(statusEffect, ActionType.OnUse, 1f, item.ParentInventory?.Owner as Character);
		}
	}

	private void ValueChanged(CustomInterfaceElement numberInputElement, float value)
	{
		if (numberInputElement != null)
		{
			numberInputElement.Signal = value.ToString();
			SetPropertyValueToSignal(numberInputElement);
		}
	}

	public override void Update(float deltaTime, Camera cam)
	{
		foreach (CustomInterfaceElement customInterfaceElement in customInterfaceElementList)
		{
			if (customInterfaceElement.GetValueInterval > 0f)
			{
				customInterfaceElement.GetValueTimer -= deltaTime;
				if (customInterfaceElement.GetValueTimer <= 0f)
				{
					SetSignalToPropertyValue(customInterfaceElement);
					customInterfaceElement.GetValueTimer = customInterfaceElement.GetValueInterval;
				}
			}
			if (!customInterfaceElement.ContinuousSignal && customInterfaceElement.PropertyName != "Voltage")
			{
				continue;
			}
			if (!string.IsNullOrEmpty(customInterfaceElement.Signal) && customInterfaceElement.Connection != null)
			{
				item.SendSignal(new Signal(customInterfaceElement.State ? customInterfaceElement.Signal : "0", 0, null, item), customInterfaceElement.Connection);
			}
			foreach (StatusEffect statusEffect in customInterfaceElement.StatusEffects)
			{
				item.ApplyStatusEffect(statusEffect, customInterfaceElement.State ? ActionType.OnUse : ActionType.OnSecondaryUse, 1f, null, null, null, isNetworkEvent: true, checkCondition: false);
			}
		}
	}

	public override void UpdateBroken(float deltaTime, Camera cam)
	{
		Update(deltaTime, cam);
	}

	public override XElement Save(XElement parentElement)
	{
		labels = customInterfaceElementList.Select((CustomInterfaceElement ci) => ci.Label).ToArray();
		signals = customInterfaceElementList.Select((CustomInterfaceElement ci) => ci.Signal).ToArray();
		elementStates = customInterfaceElementList.Select((CustomInterfaceElement ci) => ci.State).ToArray();
		return base.Save(parentElement);
	}

	private static bool TryParseFloatInvariantCulture(string s, out float f)
	{
		return float.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out f);
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
