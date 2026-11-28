using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace Barotrauma;

internal class Wallet
{
	private readonly Queue<WalletChangedData> transactions = new Queue<WalletChangedData>();

	public bool ShouldForceUpdate;

	public static readonly Wallet Invalid = new InvalidWallet();

	public const string LowerCaseSaveElementName = "wallet";

	private const string AttributeNameBalance = "balance";

	private const string AttributeNameRewardDistribution = "rewarddistribution";

	private const string SaveElementName = "Wallet";

	public readonly Option<Character> Owner;

	private int balance;

	private int rewardDistribution;

	public virtual int Balance
	{
		get
		{
			return balance;
		}
		set
		{
			balance = ClampBalance(value);
		}
	}

	public virtual int RewardDistribution
	{
		get
		{
			return rewardDistribution;
		}
		set
		{
			rewardDistribution = ClampRewardDistribution(value);
			if (Owner.TryUnwrap(out Character outValue))
			{
				CharacterInfo info = outValue.Info;
				if (info != null)
				{
					info.LastRewardDistribution = Option.Some(rewardDistribution);
				}
			}
		}
	}

	public void ForceUpdate()
	{
		SettingsChanged(Option<int>.Some(0), Option<int>.None());
		ShouldForceUpdate = true;
	}

	public bool HasTransactions()
	{
		return transactions.Count > 0;
	}

	public NetWalletTransaction DequeueAndMergeTransactions(ushort id)
	{
		Option<ushort> characterID = ((id == 0) ? Option<ushort>.None() : Option<ushort>.Some(id));
		WalletChangedData changedData = new WalletChangedData
		{
			BalanceChanged = Option<int>.None(),
			RewardDistributionChanged = Option<int>.None()
		};
		WalletChangedData result;
		while (transactions.TryDequeue(out result))
		{
			changedData = changedData.MergeInto(result);
		}
		return new NetWalletTransaction
		{
			CharacterID = characterID,
			ChangedData = changedData,
			Info = CreateWalletInfo()
		};
	}

	public Wallet(Option<Character> owner)
	{
		Owner = owner;
	}

	public Wallet(Option<Character> owner, XElement element)
		: this(owner)
	{
		balance = ClampBalance(element.GetAttributeInt("balance", 0));
		rewardDistribution = ClampBalance(element.GetAttributeInt("rewarddistribution", 0));
	}

	public XElement Save()
	{
		return new XElement("Wallet", new XAttribute("balance", Balance), new XAttribute("rewarddistribution", RewardDistribution));
	}

	public bool TryDeduct(int price)
	{
		if (!CanAfford(price))
		{
			return false;
		}
		Deduct(price);
		return true;
	}

	public bool CanAfford(int price)
	{
		return Balance >= price;
	}

	public void Refund(int price)
	{
		Give(price);
	}

	public void Give(int amount)
	{
		Balance += amount;
		SettingsChanged(Option<int>.Some(amount), Option<int>.None());
	}

	public void Deduct(int price)
	{
		Balance -= price;
		SettingsChanged(Option<int>.Some(-price), Option<int>.None());
	}

	public void SetRewardDistribution(int value)
	{
		int num = RewardDistribution;
		RewardDistribution = value;
		SettingsChanged(Option<int>.None(), Option<int>.Some(RewardDistribution - num));
	}

	public WalletInfo CreateWalletInfo()
	{
		return new WalletInfo
		{
			Balance = Balance,
			RewardDistribution = RewardDistribution
		};
	}

	public string GetOwnerLogName()
	{
		if (!Owner.TryUnwrap(out Character outValue))
		{
			return "the bank";
		}
		return outValue.Name;
	}

	private void SettingsChanged(Option<int> balanceChanged, Option<int> rewardChanged)
	{
		transactions.Enqueue(new WalletChangedData
		{
			BalanceChanged = balanceChanged,
			RewardDistributionChanged = rewardChanged
		});
	}

	private static int ClampBalance(int value)
	{
		return Math.Clamp(value, 0, 1073741823);
	}

	private static int ClampRewardDistribution(int value)
	{
		return Math.Clamp(value, 0, 100);
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
