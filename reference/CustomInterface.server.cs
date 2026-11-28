using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Networking;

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

	private string[] labels;

	private string[] signals;

	private bool[] elementStates;

	private readonly List<CustomInterfaceElement> customInterfaceElementList = new List<CustomInterfaceElement>();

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
				}
			}
		}
	}

	[Serialize(false, IsPropertySaveable.Yes, "", "", false)]
	public bool ShowInsufficientPowerWarning { get; set; }

	public void ServerEventRead(IReadMessage msg, Client c)
	{
		bool[] array = new bool[customInterfaceElementList.Count];
		string[] array2 = new string[customInterfaceElementList.Count];
		for (int i = 0; i < customInterfaceElementList.Count; i++)
		{
			CustomInterfaceElement customInterfaceElement = customInterfaceElementList[i];
			switch (customInterfaceElement.InputType)
			{
			case CustomInterfaceElement.InputTypeOption.Number:
			case CustomInterfaceElement.InputTypeOption.Text:
				array2[i] = msg.ReadString();
				break;
			case CustomInterfaceElement.InputTypeOption.Button:
			case CustomInterfaceElement.InputTypeOption.TickBox:
				array[i] = msg.ReadBoolean();
				break;
			}
		}
		CustomInterfaceElement btnElement = null;
		if ((c.Character != null && base.DrawHudWhenEquipped && item.ParentInventory?.Owner == c.Character) || item.CanClientAccess(c))
		{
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
						if (int.TryParse(array2[j], out var result))
						{
							ValueChanged(customInterfaceElement2, result);
						}
						break;
					}
					case NumberType.Float:
					{
						if (TryParseFloatInvariantCulture(array2[j], out var f))
						{
							ValueChanged(customInterfaceElement2, f);
						}
						break;
					}
					}
					break;
				case CustomInterfaceElement.InputTypeOption.Text:
					TextChanged(customInterfaceElement2, array2[j]);
					break;
				case CustomInterfaceElement.InputTypeOption.TickBox:
					TickBoxToggled(customInterfaceElement2, array[j]);
					break;
				case CustomInterfaceElement.InputTypeOption.Button:
					if (array[j])
					{
						btnElement = customInterfaceElement2;
						ButtonClicked(customInterfaceElement2);
					}
					break;
				}
			}
		}
		item.CreateServerEvent(this, new EventData(btnElement));
		item.CreateServerEvent(this);
	}

	public void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData extraData = null)
	{
		for (int i = 0; i < customInterfaceElementList.Count; i++)
		{
			CustomInterfaceElement customInterfaceElement = customInterfaceElementList[i];
			switch (customInterfaceElement.InputType)
			{
			case CustomInterfaceElement.InputTypeOption.Number:
			case CustomInterfaceElement.InputTypeOption.Text:
				msg.WriteString(customInterfaceElement.Signal);
				break;
			case CustomInterfaceElement.InputTypeOption.TickBox:
				msg.WriteBoolean(customInterfaceElement.State);
				break;
			case CustomInterfaceElement.InputTypeOption.Button:
				msg.WriteBoolean(extraData is Item.ComponentStateEventData && ((Item.ComponentStateEventData)(object)extraData).ComponentData is EventData eventData && eventData.BtnElement == customInterfaceElementList[i]);
				break;
			}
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
		if (!customInterfaceElementList.Any())
		{
			return;
		}
		CoroutineManager.Invoke(delegate
		{
			if (item.FullyInitialized && !item.Removed)
			{
				item.CreateServerEvent(this);
			}
		}, 0.1f);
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
