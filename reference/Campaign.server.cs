using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Xml.Linq;
using Barotrauma.Extensions;
using Barotrauma.IO;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace Barotrauma;

internal class MultiPlayerCampaign : CampaignMode
{
	private class SavedExperiencePoints
	{
		public readonly Option<AccountId> AccountId;

		public readonly Address Address;

		public readonly int ExperiencePoints;

		public SavedExperiencePoints(Client client)
		{
			AccountId = client.AccountId;
			Address = client.Connection.Endpoint.Address;
			ExperiencePoints = (client.Character?.Info?.ExperiencePoints).GetValueOrDefault();
		}

		public SavedExperiencePoints(XElement element)
		{
			AccountId = Barotrauma.Networking.AccountId.Parse(element.GetAttributeString("accountid", null) ?? element.GetAttributeString("steamid", ""));
			Address = Address.Parse(element.GetAttributeString("address", null) ?? element.GetAttributeString("endpoint", "")).Fallback(new UnknownAddress());
			ExperiencePoints = element.GetAttributeInt("points", 0);
		}
	}

	[Flags]
	public enum NetFlags : ushort
	{
		Misc = 1,
		MapAndMissions = 2,
		UpgradeManager = 4,
		SubList = 8,
		ItemsInBuyCrate = 0x10,
		ItemsInSellFromSubCrate = 0x20,
		PurchasedItems = 0x80,
		SoldItems = 0x100,
		Reputation = 0x200,
		CharacterInfo = 0x800
	}

	private readonly List<CharacterCampaignData> characterData = new List<CharacterCampaignData>();

	private readonly Dictionary<ushort, Wallet> walletsToCheck = new Dictionary<ushort, Wallet>();

	private readonly HashSet<NetWalletTransaction> transactions = new HashSet<NetWalletTransaction>();

	private const float clientCheckInterval = 10f;

	private float clientCheckTimer = 10f;

	public List<CharacterCampaignData> replacedCharacterDataBackup = new List<CharacterCampaignData>();

	private bool forceMapUI;

	private readonly List<SavedExperiencePoints> savedExperiencePoints = new List<SavedExperiencePoints>();

	private bool purchasedHullRepairs;

	private bool purchasedLostShuttles;

	private bool purchasedItemRepairs;

	private readonly List<CharacterCampaignData> discardedCharacters = new List<CharacterCampaignData>();

	private readonly Dictionary<NetFlags, ushort> lastUpdateID;

	private ushort lastSaveID;

	private static byte currentCampaignID;

	public bool ForceMapUI
	{
		get
		{
			return forceMapUI;
		}
		set
		{
			if (forceMapUI != value)
			{
				forceMapUI = value;
				IncrementLastUpdateIdForFlag(NetFlags.MapAndMissions);
			}
		}
	}

	public bool GameOver { get; private set; }

	public override bool Paused
	{
		get
		{
			if (!ForceMapUI)
			{
				return CoroutineManager.IsCoroutineRunning("LevelTransition");
			}
			return true;
		}
	}

	public override bool PurchasedHullRepairs
	{
		get
		{
			return purchasedHullRepairs;
		}
		set
		{
			if (purchasedHullRepairs != value)
			{
				purchasedHullRepairs = value;
				PurchasedHullRepairsInLatestSave |= value;
				IncrementLastUpdateIdForFlag(NetFlags.Misc);
				DebugConsole.NewMessage("Set PurchasedHullRepairs to " + PurchasedHullRepairs, Color.Cyan);
			}
		}
	}

	public override bool PurchasedLostShuttles
	{
		get
		{
			return purchasedLostShuttles;
		}
		set
		{
			if (purchasedLostShuttles != value)
			{
				purchasedLostShuttles = value;
				PurchasedLostShuttlesInLatestSave |= value;
				IncrementLastUpdateIdForFlag(NetFlags.Misc);
			}
		}
	}

	public override bool PurchasedItemRepairs
	{
		get
		{
			return purchasedItemRepairs;
		}
		set
		{
			if (purchasedItemRepairs != value)
			{
				purchasedItemRepairs = value;
				PurchasedItemRepairsInLatestSave |= value;
				IncrementLastUpdateIdForFlag(NetFlags.Misc);
			}
		}
	}

	public ushort LastSaveID
	{
		get
		{
			if (GameMain.Server != null && lastSaveID < 1)
			{
				lastSaveID++;
			}
			return lastSaveID;
		}
		set
		{
			IncrementLastUpdateIdForFlag(NetFlags.Misc);
			lastSaveID = value;
		}
	}

	public byte CampaignID { get; set; }

	public byte RoundID { get; set; }

	public override Wallet GetWallet(Client client = null)
	{
		if (client == null)
		{
			throw new ArgumentNullException("client", "Client should not be null in multiplayer");
		}
		Character character = client.Character;
		if (character != null)
		{
			return character.Wallet;
		}
		return Wallet.Invalid;
	}

	public static void StartNewCampaign(string savePath, string subPath, string seed, CampaignSettings startingSettings)
	{
		if (!string.IsNullOrWhiteSpace(savePath))
		{
			GameMain.GameSession = new GameSession(new SubmarineInfo(subPath), Option.None, CampaignDataPath.CreateRegular(savePath), GameModePreset.MultiPlayerCampaign, startingSettings, seed);
			GameMain.NetLobbyScreen.ToggleCampaignMode(enabled: true);
			SaveUtil.SaveGame(GameMain.GameSession.DataPath);
			DebugConsole.NewMessage("Campaign started!", Color.Cyan);
			DebugConsole.NewMessage("Current location: " + GameMain.GameSession.Map.CurrentLocation.DisplayName, Color.Cyan);
			((MultiPlayerCampaign)GameMain.GameSession.GameMode).LoadInitialLevel();
		}
	}

	public static void LoadCampaign(CampaignDataPath path, Client client)
	{
		GameMain.NetLobbyScreen.ToggleCampaignMode(enabled: true);
		try
		{
			SaveUtil.LoadGame(path);
			if (!(GameMain.GameSession.GameMode is MultiPlayerCampaign multiPlayerCampaign))
			{
				DebugConsole.ThrowError("Failed to load a campaign. Unexpected game mode: " + GameMain.GameSession.GameMode);
				return;
			}
			multiPlayerCampaign.LastSaveID++;
		}
		catch (Exception ex)
		{
			string text = "Error while loading the save " + path.LoadPath;
			if (client != null)
			{
				GameMain.Server?.SendDirectChatMessage($"{text}: {ex.Message}\n{ex.StackTrace}", client, ChatMessageType.Error);
			}
			DebugConsole.ThrowError(text, ex);
			return;
		}
		DebugConsole.NewMessage("Campaign loaded!", Color.Cyan);
		DebugConsole.NewMessage((GameMain.GameSession.Map.SelectedLocation == null) ? GameMain.GameSession.Map.CurrentLocation.DisplayName : (GameMain.GameSession.Map.CurrentLocation.DisplayName + " -> " + GameMain.GameSession.Map.SelectedLocation.DisplayName), Color.Cyan);
	}

	protected override void LoadInitialLevel()
	{
		base.NextLevel = map.SelectedConnection?.LevelData ?? map.CurrentLocation.LevelData;
		base.MirrorLevel = false;
		GameMain.Server.TryStartGame();
	}

	public static void StartCampaignSetup()
	{
		DebugConsole.NewMessage("********* CAMPAIGN SETUP *********", Color.White);
		DebugConsole.ShowQuestionPrompt("Do you want to start a new campaign? Y/N", delegate(string arg)
		{
			if (arg.Equals("y", StringComparison.OrdinalIgnoreCase) || arg.Equals("yes", StringComparison.OrdinalIgnoreCase))
			{
				DebugConsole.ShowQuestionPrompt("Enter a save name for the campaign:", delegate(string saveName)
				{
					string savePath = SaveUtil.CreateSavePath(SaveUtil.SaveType.Multiplayer, saveName);
					StartNewCampaign(savePath, GameMain.NetLobbyScreen.SelectedSub.FilePath, GameMain.NetLobbyScreen.LevelSeed, CampaignSettings.Empty);
				});
			}
			else
			{
				SaveInfo[] saveFiles = SaveUtil.GetSaveFiles(SaveUtil.SaveType.Multiplayer, includeInCompatible: false).ToArray();
				if (saveFiles.Length == 0)
				{
					DebugConsole.ThrowError("No save files found.");
				}
				else
				{
					DebugConsole.NewMessage("Saved campaigns:", Color.White);
					for (int num = 0; num < saveFiles.Length; num++)
					{
						DebugConsole.NewMessage("   " + num + ". " + saveFiles[num].FilePath, Color.White);
					}
					DebugConsole.ShowQuestionPrompt("Select a save file to load (0 - " + (saveFiles.Length - 1) + "):", delegate(string selectedSave)
					{
						int result = -1;
						if (int.TryParse(selectedSave, out result))
						{
							if (result >= 0 && result < saveFiles.Length)
							{
								try
								{
									LoadCampaign(CampaignDataPath.CreateRegular(saveFiles[result].FilePath), null);
									return;
								}
								catch (Exception e)
								{
									DebugConsole.ThrowError("Failed to load the campaign.", e);
									return;
								}
							}
							DebugConsole.ThrowError("Invalid save file index.");
						}
					});
				}
			}
		});
	}

	public override void Start()
	{
		base.Start();
		IncrementAllLastUpdateIds();
	}

	private static bool IsOwner(Client client)
	{
		if (client != null)
		{
			return client.Connection == GameMain.Server.OwnerConnection;
		}
		return false;
	}

	public void SaveExperiencePoints(Client client)
	{
		ClearSavedExperiencePoints(client);
		savedExperiencePoints.Add(new SavedExperiencePoints(client));
	}

	public int GetSavedExperiencePoints(Client client)
	{
		return savedExperiencePoints.Find((SavedExperiencePoints s) => client.AccountId == s.AccountId || client.Connection.Endpoint.Address == s.Address)?.ExperiencePoints ?? 0;
	}

	public void ClearSavedExperiencePoints(Client client)
	{
		savedExperiencePoints.RemoveAll((SavedExperiencePoints s) => client.AccountId == s.AccountId || client.Connection.Endpoint.Address == s.Address);
	}

	public void RefreshCharacterCampaignData(Character character, bool refreshHealthData)
	{
		characterData.FirstOrDefault((CharacterCampaignData c) => c.CharacterInfo == character.Info)?.Refresh(character, refreshHealthData);
	}

	public void SavePlayers()
	{
		foreach (Client c in GameMain.Server.ConnectedClients)
		{
			if (c.Character != null && c.Character.Info == null)
			{
				c.Character = null;
			}
			CharacterInfo characterInfo = c.Character?.Info;
			CharacterCampaignData characterCampaignData = characterData.Find((CharacterCampaignData d) => d.MatchesClient(c));
			if (characterCampaignData != null)
			{
				if (!characterCampaignData.HasSpawned)
				{
					continue;
				}
				if (characterInfo == null)
				{
					characterInfo = characterCampaignData.CharacterInfo;
				}
			}
			if (characterInfo != null && !characterInfo.Discarded)
			{
				CauseOfDeath causeOfDeath = characterInfo.CauseOfDeath;
				bool flag = causeOfDeath != null && causeOfDeath.Type == CauseOfDeathType.Disconnected;
				bool flag2 = characterInfo.CauseOfDeath != null && !flag;
				if (flag2)
				{
					characterInfo.ApplyDeathEffects();
				}
				c.CharacterInfo = characterInfo;
				if (c.Character != null || flag2)
				{
					SetClientCharacterData(c);
				}
			}
		}
		List<CharacterCampaignData> list = new List<CharacterCampaignData>(characterData);
		foreach (CharacterCampaignData data in list)
		{
			if (!data.HasSpawned || GameMain.Server.ConnectedClients.Any((Client client) => data.MatchesClient(client)))
			{
				continue;
			}
			Character character = Character.CharacterList.Find((Character character2) => character2.Info == data.CharacterInfo && !character2.IsHusk);
			if (character != null)
			{
				if (character.IsDead)
				{
					CauseOfDeath causeOfDeath2 = character.CauseOfDeath;
					if (causeOfDeath2 == null || causeOfDeath2.Type != CauseOfDeathType.Disconnected)
					{
						goto IL_0212;
					}
				}
				characterData.RemoveAll((CharacterCampaignData cd) => cd.IsDuplicate(data));
				CharacterCampaignData characterCampaignData2 = data;
				CauseOfDeath causeOfDeath3 = character.CauseOfDeath;
				characterCampaignData2.Refresh(character, causeOfDeath3 == null || causeOfDeath3.Type != CauseOfDeathType.Disconnected);
				characterData.Add(data);
				continue;
			}
			goto IL_0212;
			IL_0212:
			CauseOfDeath causeOfDeath = data.CharacterInfo.CauseOfDeath;
			if (causeOfDeath == null || causeOfDeath.Type != CauseOfDeathType.Disconnected)
			{
				data.CharacterInfo.ApplyDeathEffects();
				data.Reset();
			}
		}
		MoveDiscardedCharacterBalancesToBank();
		characterData.ForEach(delegate(CharacterCampaignData cd)
		{
			cd.HasSpawned = false;
		});
		foreach (CharacterCampaignData characterDatum in characterData)
		{
			base.CrewManager.RemoveCharacterInfo(characterDatum.CharacterInfo);
		}
		SavePets();
		foreach (Character character2 in Character.CharacterList)
		{
			if (character2.Inventory == null)
			{
				continue;
			}
			if (Level.Loaded.Type == LevelData.LevelType.Outpost && character2.Submarine != Level.Loaded.StartOutpost)
			{
				base.Map.CurrentLocation.RegisterTakenItems(character2.Inventory.AllItems.Where((Item it) => it.SpawnedInCurrentOutpost && it.OriginalModuleIndex > 0));
			}
			if (character2.Info != null && character2.IsBot)
			{
				if (character2.IsDead)
				{
					CauseOfDeath causeOfDeath4 = character2.CauseOfDeath;
					if (causeOfDeath4 == null || causeOfDeath4.Type != CauseOfDeathType.Disconnected)
					{
						base.CrewManager.RemoveCharacterInfo(character2.Info);
					}
				}
				character2.Info.HealthData = new XElement("health");
				character2.CharacterHealth.Save(character2.Info.HealthData);
				character2.Info.InventoryData = new XElement("inventory");
				character2.SaveInventory();
				character2.Info.SaveOrderData();
			}
			character2.Inventory.DeleteAllItems();
		}
		SaveActiveOrders();
	}

	public void MoveDiscardedCharacterBalancesToBank()
	{
		foreach (CharacterCampaignData discardedCharacter in discardedCharacters)
		{
			if (discardedCharacter.WalletData != null)
			{
				Wallet wallet = Character.CharacterList.Find((Character c) => c.Info == discardedCharacter.CharacterInfo)?.Wallet ?? new Wallet(Option<Character>.None(), discardedCharacter.WalletData);
				Bank.Give(wallet.Balance);
			}
		}
		discardedCharacters.Clear();
	}

	protected override IEnumerable<CoroutineStatus> DoLevelTransition(TransitionType transitionType, LevelData newLevel, Submarine leavingSub, bool mirror)
	{
		IncrementAllLastUpdateIds();
		switch (transitionType)
		{
		case TransitionType.None:
			throw new InvalidOperationException("Level transition failed (no transitions available).");
		case TransitionType.ReturnToPreviousLocation:
			map.SelectLocation(-1);
			break;
		case TransitionType.ProgressToNextLocation:
			base.Map.MoveToNextLocation();
			TotalPassedLevels++;
			break;
		case TransitionType.End:
			EndCampaign();
			base.IsFirstRound = true;
			break;
		case TransitionType.ProgressToNextEmptyLocation:
			base.Map.Visit(base.Map.CurrentLocation);
			TotalPassedLevels++;
			break;
		}
		base.Map.ProgressWorld(this, transitionType, GameMain.GameSession.RoundDuration);
		bool flag = GameMain.Server.ConnectedClients.Any((Client c) => c.InGame && c.Character != null && !c.Character.IsDead);
		if (flag)
		{
			foreach (Client connectedClient in GameMain.Server.ConnectedClients)
			{
				if (connectedClient.Character?.HasAbilityFlag(AbilityFlags.RetainExperienceForNewCharacter) ?? false)
				{
					(GameMain.GameSession?.GameMode as MultiPlayerCampaign)?.SaveExperiencePoints(connectedClient);
				}
			}
			GameMain.GameSession.EventManager.StoreEventDataAtRoundEnd();
		}
		List<Mission> missions = GameMain.GameSession.Missions.ToList();
		GameMain.GameSession.EndRound("", transitionType);
		if (flag)
		{
			SavePlayers();
			yield return CoroutineStatus.Running;
			CampaignMode.LeaveUnconnectedSubs(leavingSub);
			base.NextLevel = newLevel;
			GameMain.GameSession.SubmarineInfo = new SubmarineInfo(GameMain.GameSession.Submarine);
			SaveUtil.SaveGame(GameMain.GameSession.DataPath);
		}
		else
		{
			PendingSubmarineSwitch = null;
			GameMain.Server.EndGame();
			LoadCampaign(GameMain.GameSession.DataPath, null);
			LastSaveID++;
			IncrementAllLastUpdateIds();
			yield return CoroutineStatus.Success;
		}
		base.CrewManager?.ClearCurrentOrders();
		GameMain.Server.EndGame(transitionType, wasSaved: true, missions);
		ForceMapUI = false;
		base.NextLevel = newLevel;
		base.MirrorLevel = mirror;
		yield return new WaitForSeconds(2.5f);
		if (transitionType != TransitionType.End)
		{
			GameMain.Server.TryStartGame();
		}
		yield return CoroutineStatus.Success;
	}

	public bool CanPurchaseSub(SubmarineInfo info, Client client)
	{
		if (CanAfford(info.GetPrice(), client))
		{
			return GetCampaignSubs().Contains(info);
		}
		return false;
	}

	public void DiscardClientCharacterData(Client client)
	{
		foreach (CharacterCampaignData item in characterData.ToList())
		{
			if (item.MatchesClient(client))
			{
				if (!discardedCharacters.Any((CharacterCampaignData d) => d.MatchesClient(client)))
				{
					discardedCharacters.Add(item);
				}
				DebugConsole.Log($"Client \"{client}\" discarded the character ({item.Name})");
				item.CharacterInfo.Discarded = true;
				characterData.Remove(item);
				IncrementLastUpdateIdForFlag(NetFlags.CharacterInfo);
			}
		}
	}

	public CharacterCampaignData GetClientCharacterData(Client client)
	{
		return characterData.Find((CharacterCampaignData cd) => cd.MatchesClient(client));
	}

	public CharacterCampaignData GetCharacterData(CharacterInfo characterInfo)
	{
		return characterData.Find((CharacterCampaignData cd) => cd.CharacterInfo == characterInfo);
	}

	public CharacterCampaignData SetClientCharacterData(Client client)
	{
		characterData.RemoveAll((CharacterCampaignData cd) => cd.MatchesClient(client));
		CharacterCampaignData characterCampaignData = new CharacterCampaignData(client);
		characterData.Add(characterCampaignData);
		IncrementLastUpdateIdForFlag(NetFlags.CharacterInfo);
		return characterCampaignData;
	}

	public void AssignClientCharacterInfos(IEnumerable<Client> connectedClients)
	{
		foreach (Client connectedClient in connectedClients)
		{
			if (!connectedClient.SpectateOnly || !GameMain.Server.ServerSettings.AllowSpectating)
			{
				CharacterCampaignData clientCharacterData = GetClientCharacterData(connectedClient);
				if (clientCharacterData != null)
				{
					connectedClient.CharacterInfo = clientCharacterData.CharacterInfo;
				}
			}
		}
		IncrementLastUpdateIdForFlag(NetFlags.CharacterInfo);
	}

	public Dictionary<Client, Job> GetAssignedJobs(IEnumerable<Client> connectedClients)
	{
		Dictionary<Client, Job> dictionary = new Dictionary<Client, Job>();
		foreach (Client connectedClient in connectedClients)
		{
			CharacterCampaignData clientCharacterData = GetClientCharacterData(connectedClient);
			if (clientCharacterData != null)
			{
				dictionary.Add(connectedClient, clientCharacterData.CharacterInfo.Job);
			}
		}
		return dictionary;
	}

	public override void Update(float deltaTime)
	{
		if (CoroutineManager.IsCoroutineRunning("LevelTransition"))
		{
			return;
		}
		base.Map?.Radiation?.UpdateRadiation(deltaTime);
		base.Update(deltaTime);
		MedicalClinic?.Update(deltaTime);
		if (Level.Loaded != null)
		{
			LevelData nextLevel;
			if (Level.Loaded.Type == LevelData.LevelType.LocationConnection)
			{
				Submarine leavingSub;
				TransitionType availableTransition = GetAvailableTransition(out nextLevel, out leavingSub);
				if (availableTransition == TransitionType.End || (Level.Loaded.IsEndBiome && availableTransition == TransitionType.ProgressToNextLocation))
				{
					LoadNewLevel();
				}
				else if (GameMain.Server.ConnectedClients.Count == 0 || GameMain.Server.ConnectedClients.Any((Client c) => c.InGame && c.Character != null && !c.Character.IsDead))
				{
					if (availableTransition == TransitionType.ProgressToNextLocation && Level.Loaded.EndOutpost != null && Level.Loaded.EndOutpost.DockedTo.Contains(leavingSub))
					{
						LoadNewLevel();
					}
					else if (availableTransition == TransitionType.ReturnToPreviousLocation && Level.Loaded.StartOutpost != null && Level.Loaded.StartOutpost.DockedTo.Contains(leavingSub))
					{
						LoadNewLevel();
					}
				}
			}
			else if (Level.Loaded.IsEndBiome)
			{
				Submarine leavingSub2;
				TransitionType availableTransition2 = GetAvailableTransition(out nextLevel, out leavingSub2);
				if (availableTransition2 == TransitionType.ProgressToNextLocation)
				{
					LoadNewLevel();
				}
			}
			else if (Level.Loaded.Type == LevelData.LevelType.Outpost)
			{
				KeepCharactersCloseToOutpost(deltaTime);
			}
		}
		UpdateClientsToCheck(deltaTime);
		UpdateWallets();
	}

	private void UpdateClientsToCheck(float deltaTime)
	{
		if (clientCheckTimer < 10f)
		{
			clientCheckTimer += deltaTime;
			return;
		}
		clientCheckTimer = 0f;
		walletsToCheck.Clear();
		walletsToCheck.Add(0, Bank);
		foreach (Character sessionCrewCharacter in GameSession.GetSessionCrewCharacters(CharacterType.Player))
		{
			walletsToCheck.Add(sessionCrewCharacter.ID, sessionCrewCharacter.Wallet);
		}
	}

	private void UpdateWallets()
	{
		foreach (var (id, wallet2) in walletsToCheck)
		{
			if (wallet2.HasTransactions())
			{
				NetWalletTransaction item = wallet2.DequeueAndMergeTransactions(id);
				if (wallet2.ShouldForceUpdate || !item.ChangedData.BalanceChanged.IsNone() || !item.ChangedData.RewardDistributionChanged.IsNone())
				{
					transactions.Add(item);
					wallet2.ShouldForceUpdate = false;
				}
			}
		}
		if (transactions.Count == 0)
		{
			return;
		}
		NetWalletUpdate netWalletUpdate = new NetWalletUpdate
		{
			Transactions = transactions.ToArray()
		};
		transactions.Clear();
		foreach (Client connectedClient in GameMain.Server.ConnectedClients)
		{
			IWriteMessage msg = new WriteOnlyMessage().WithHeader(ServerPacketHeader.MONEY);
			((INetSerializableStruct)netWalletUpdate).Write(msg);
			GameMain.Server?.ServerPeer?.Send(msg, connectedClient.Connection, DeliveryMethod.Reliable);
		}
	}

	public override void End(TransitionType transitionType = TransitionType.None)
	{
		GameOver = !GameMain.Server.ConnectedClients.Any((Client c) => c.InGame && c.Character != null && !c.Character.IsDead);
		base.End(transitionType);
	}

	private bool IsFlagRequired(Client c, NetFlags flag)
	{
		if (c.LastRecvCampaignUpdate.TryGetValue(flag, out var value))
		{
			return NetIdUtils.IdMoreRecent(GetLastUpdateIdForFlag(flag), value);
		}
		return true;
	}

	public void ServerWrite(IWriteMessage msg, Client c)
	{
		NetFlags netFlags = lastUpdateID.Keys.Where((NetFlags k) => IsFlagRequired(c, k)).Aggregate((NetFlags)0, (NetFlags f1, NetFlags f2) => f1 | f2);
		msg.WriteUInt16((ushort)netFlags);
		msg.WriteBoolean(base.IsFirstRound);
		msg.WriteByte(CampaignID);
		msg.WriteByte(RoundID);
		msg.WriteUInt16(lastSaveID);
		msg.WriteString(map.Seed);
		if (netFlags.HasFlag(NetFlags.Misc))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.Misc));
			msg.WriteBoolean(PurchasedHullRepairs);
			msg.WriteBoolean(PurchasedItemRepairs);
			msg.WriteBoolean(PurchasedLostShuttles);
		}
		if (netFlags.HasFlag(NetFlags.MapAndMissions))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.MapAndMissions));
			msg.WriteBoolean(ForceMapUI);
			msg.WriteBoolean(map.AllowDebugTeleport);
			msg.WriteUInt16((map.CurrentLocationIndex == -1) ? ushort.MaxValue : ((ushort)map.CurrentLocationIndex));
			msg.WriteUInt16((map.SelectedLocationIndex == -1) ? ushort.MaxValue : ((ushort)map.SelectedLocationIndex));
			if (map.CurrentLocation != null)
			{
				msg.WriteByte((byte)map.CurrentLocation.AvailableMissions.Count());
				foreach (Mission availableMission in map.CurrentLocation.AvailableMissions)
				{
					msg.WriteIdentifier(availableMission.Prefab.Identifier);
					if (availableMission.Locations[0] == availableMission.Locations[1])
					{
						msg.WriteByte(byte.MaxValue);
						continue;
					}
					Location missionDestination = ((availableMission.Locations[0] == map.CurrentLocation) ? availableMission.Locations[1] : availableMission.Locations[0]);
					LocationConnection item = map.CurrentLocation.Connections.Find((LocationConnection locationConnection) => locationConnection.OtherLocation(map.CurrentLocation) == missionDestination);
					msg.WriteByte((byte)map.CurrentLocation.Connections.IndexOf(item));
				}
			}
			else
			{
				msg.WriteByte(0);
			}
			IEnumerable<int> selectedMissionIndices = map.GetSelectedMissionIndices();
			msg.WriteByte((byte)selectedMissionIndices.Count());
			foreach (int item2 in selectedMissionIndices)
			{
				msg.WriteByte((byte)item2);
			}
			WriteStores(msg);
		}
		int level;
		if (netFlags.HasFlag(NetFlags.SubList))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.SubList));
			IReadOnlyList<SubmarineInfo> subList = GameMain.NetLobbyScreen.GetSubList();
			List<int> list = new List<int>();
			int i = 0;
			while (i < subList.Count)
			{
				if (GameMain.GameSession.OwnedSubmarines.Any((SubmarineInfo s) => s.Name == subList[i].Name))
				{
					list.Add(i);
				}
				level = i++;
			}
			msg.WriteUInt16((ushort)list.Count);
			foreach (int item3 in list)
			{
				msg.WriteUInt16((ushort)item3);
			}
		}
		if (netFlags.HasFlag(NetFlags.UpgradeManager))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.UpgradeManager));
			msg.WriteUInt16((ushort)UpgradeManager.PendingUpgrades.Count);
			foreach (PurchasedUpgrade pendingUpgrade in UpgradeManager.PendingUpgrades)
			{
				pendingUpgrade.Deconstruct(out UpgradePrefab prefab, out UpgradeCategory category, out level);
				UpgradePrefab upgradePrefab = prefab;
				UpgradeCategory upgradeCategory = category;
				int num = level;
				msg.WriteIdentifier(upgradePrefab.Identifier);
				msg.WriteIdentifier(upgradeCategory.Identifier);
				msg.WriteByte((byte)num);
			}
			msg.WriteUInt16((ushort)UpgradeManager.PurchasedItemSwaps.Count);
			foreach (PurchasedItemSwap purchasedItemSwap in UpgradeManager.PurchasedItemSwaps)
			{
				msg.WriteUInt16(purchasedItemSwap.ItemToRemove.ID);
				msg.WriteIdentifier(purchasedItemSwap.ItemToInstall?.Identifier ?? Identifier.Empty);
			}
		}
		if (netFlags.HasFlag(NetFlags.ItemsInBuyCrate))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.ItemsInBuyCrate));
			WriteItems(msg, CargoManager.ItemsInBuyCrate);
			WriteStores(msg);
		}
		if (netFlags.HasFlag(NetFlags.ItemsInSellFromSubCrate))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.ItemsInSellFromSubCrate));
			WriteItems(msg, CargoManager.ItemsInSellFromSubCrate);
			WriteStores(msg);
		}
		if (netFlags.HasFlag(NetFlags.PurchasedItems))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.PurchasedItems));
			WriteItems(msg, CargoManager.PurchasedItems);
			WriteStores(msg);
		}
		if (netFlags.HasFlag(NetFlags.SoldItems))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.SoldItems));
			WriteItems(msg, CargoManager.SoldItems);
			WriteStores(msg);
		}
		if (netFlags.HasFlag(NetFlags.Reputation))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.Reputation));
			msg.WriteByte((byte)base.Factions.Count);
			foreach (Faction faction in base.Factions)
			{
				msg.WriteIdentifier(faction.Prefab.Identifier);
				msg.WriteSingle(faction.Reputation.Value);
			}
		}
		if (netFlags.HasFlag(NetFlags.CharacterInfo))
		{
			msg.WriteUInt16(GetLastUpdateIdForFlag(NetFlags.CharacterInfo));
			CharacterCampaignData clientCharacterData = GetClientCharacterData(c);
			if (clientCharacterData?.CharacterInfo == null)
			{
				msg.WriteBoolean(val: false);
				return;
			}
			msg.WriteBoolean(val: true);
			clientCharacterData.CharacterInfo.ServerWrite(msg);
		}
		void WriteStores(IWriteMessage writeMessage)
		{
			if (map.CurrentLocation != null)
			{
				bool flag = map.CurrentLocation.Stores != null && map.CurrentLocation.Stores.Any();
				writeMessage.WriteBoolean(flag);
				if (flag)
				{
					writeMessage.WriteByte((byte)map.CurrentLocation.Stores.Count);
					foreach (Location.StoreInfo value in map.CurrentLocation.Stores.Values)
					{
						writeMessage.WriteIdentifier(value.Identifier);
						writeMessage.WriteUInt16((ushort)value.Balance);
					}
				}
			}
			else
			{
				writeMessage.WriteByte(0);
				writeMessage.WriteBoolean(val: false);
			}
		}
	}

	public void ServerRead(IReadMessage msg, Client sender)
	{
		ushort num = msg.ReadUInt16();
		ushort num2 = msg.ReadUInt16();
		byte b = msg.ReadByte();
		List<int> list = new List<int>();
		for (int i = 0; i < b; i++)
		{
			list.Add(msg.ReadByte());
		}
		bool flag = msg.ReadBoolean();
		bool flag2 = msg.ReadBoolean();
		bool flag3 = msg.ReadBoolean();
		Dictionary<Identifier, List<PurchasedItem>> dictionary = ReadPurchasedItems(msg, sender);
		Dictionary<Identifier, List<PurchasedItem>> dictionary2 = ReadPurchasedItems(msg, sender);
		Dictionary<Identifier, List<PurchasedItem>> dictionary3 = ReadPurchasedItems(msg, sender);
		Dictionary<Identifier, List<SoldItem>> dictionary4 = ReadSoldItems(msg);
		ushort num3 = msg.ReadUInt16();
		List<PurchasedUpgrade> list2 = new List<PurchasedUpgrade>();
		for (int j = 0; j < num3; j++)
		{
			Identifier identifier = msg.ReadIdentifier();
			UpgradePrefab upgradePrefab = UpgradePrefab.Find(identifier);
			Identifier identifier2 = msg.ReadIdentifier();
			UpgradeCategory upgradeCategory = UpgradeCategory.Find(identifier2);
			int level = msg.ReadByte();
			if (upgradeCategory != null && upgradePrefab != null)
			{
				list2.Add(new PurchasedUpgrade(upgradePrefab, upgradeCategory, level));
			}
		}
		ushort num4 = msg.ReadUInt16();
		List<PurchasedItemSwap> list3 = new List<PurchasedItemSwap>();
		for (int k = 0; k < num4; k++)
		{
			ushort iD = msg.ReadUInt16();
			Identifier identifier3 = msg.ReadIdentifier();
			ItemPrefab itemToInstall = (identifier3.IsEmpty ? null : ItemPrefab.Find(string.Empty, identifier3));
			if (Entity.FindEntityByID(iD) is Item itemToRemove)
			{
				list3.Add(new PurchasedItemSwap(itemToRemove, itemToInstall));
			}
		}
		if (num3 > 0 || num4 > 0)
		{
			IncrementLastUpdateIdForFlag(NetFlags.UpgradeManager);
		}
		int num5 = CampaignMode.GetHullRepairCost();
		int num6 = CampaignMode.GetItemRepairCost();
		int num7 = 1000;
		Location currentLocation = base.Map.CurrentLocation;
		if (currentLocation != null)
		{
			num5 = currentLocation.GetAdjustedMechanicalCost(num5);
			num6 = currentLocation.GetAdjustedMechanicalCost(num6);
			num7 = currentLocation.GetAdjustedMechanicalCost(num7);
		}
		GetWallet(sender)?.ForceUpdate();
		if (CampaignMode.AllowedToManageWallets(sender))
		{
			Bank.ForceUpdate();
		}
		if (flag && !PurchasedHullRepairs && GetBalance(sender) >= num5)
		{
			TryPurchase(sender, num5);
			PurchasedHullRepairs = true;
			GameAnalyticsManager.AddMoneySpentEvent(num5, GameAnalyticsManager.MoneySink.Service, "hullrepairs");
		}
		if (flag2 && !PurchasedItemRepairs && GetBalance(sender) >= num6)
		{
			TryPurchase(sender, num6);
			PurchasedItemRepairs = true;
			GameAnalyticsManager.AddMoneySpentEvent(num6, GameAnalyticsManager.MoneySink.Service, "devicerepairs");
		}
		if (flag3 && !PurchasedLostShuttles)
		{
			if (GameMain.GameSession?.SubmarineInfo != null && GameMain.GameSession.SubmarineInfo.LeftBehindSubDockingPortOccupied)
			{
				GameMain.Server.SendDirectChatMessage(TextManager.FormatServerMessage("ReplaceShuttleDockingPortOccupied"), sender, ChatMessageType.MessageBox);
			}
			else if (TryPurchase(sender, num7))
			{
				PurchasedLostShuttles = true;
				GameAnalyticsManager.AddMoneySpentEvent(num7, GameAnalyticsManager.MoneySink.Service, "retrieveshuttle");
			}
		}
		if (num < base.Map.Locations.Count && base.Map.AllowDebugTeleport)
		{
			base.Map.SetLocation(num);
		}
		if (CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.ManageMap))
		{
			base.Map.SelectLocation((num2 == ushort.MaxValue) ? (-1) : num2);
			if (base.Map.SelectedLocation == null)
			{
				base.Map.SelectRandomLocation(preferUndiscovered: true);
			}
			if (base.Map.SelectedConnection != null)
			{
				base.Map.SelectMission(list);
			}
			CheckTooManyMissions(base.Map.CurrentLocation, sender);
		}
		bool allowedToSellInventoryItems;
		if (HasCampaignInteractionAvailable(sender, InteractionType.Store))
		{
			Dictionary<Identifier, List<PurchasedItem>> dictionary5 = new Dictionary<Identifier, List<PurchasedItem>>();
			foreach (KeyValuePair<Identifier, List<PurchasedItem>> item4 in CargoManager.ItemsInBuyCrate)
			{
				dictionary5.Add(item4.Key, new List<PurchasedItem>(item4.Value));
			}
			foreach (KeyValuePair<Identifier, List<PurchasedItem>> item5 in dictionary5)
			{
				foreach (PurchasedItem item6 in item5.Value.ToList())
				{
					CargoManager.ModifyItemQuantityInBuyCrate(item5.Key, item6.ItemPrefab, -item6.Quantity, sender);
				}
			}
			foreach (KeyValuePair<Identifier, List<PurchasedItem>> item7 in dictionary)
			{
				foreach (PurchasedItem item in item7.Value.ToList())
				{
					if (map?.CurrentLocation?.Stores != null && map.CurrentLocation.Stores.ContainsKey(item7.Key))
					{
						int num8 = map.CurrentLocation.Stores[item7.Key].Stock.Find((PurchasedItem s) => s.ItemPrefab == item.ItemPrefab)?.Quantity ?? 0;
						int num9 = CargoManager.GetBuyCrateItem(item7.Key, item.ItemPrefab)?.Quantity ?? CargoManager.GetPurchasedItemCount(item7.Key, item.ItemPrefab);
						item.Quantity = MathHelper.Clamp(item.Quantity, 0, num8 - num9);
						CargoManager.ModifyItemQuantityInBuyCrate(item7.Key, item.ItemPrefab, item.Quantity, sender);
					}
				}
			}
			Dictionary<Identifier, List<PurchasedItem>> dictionary6 = new Dictionary<Identifier, List<PurchasedItem>>();
			foreach (KeyValuePair<Identifier, List<PurchasedItem>> purchasedItem5 in CargoManager.PurchasedItems)
			{
				dictionary6.Add(purchasedItem5.Key, new List<PurchasedItem>(purchasedItem5.Value));
			}
			foreach (Identifier key2 in dictionary3.Keys)
			{
				DebugConsole.Log($"Purchased items ({key2}):\n");
				if (dictionary6.TryGetValue(key2, out var value))
				{
					IEnumerable<PurchasedItem> source = value.Where((PurchasedItem it) => it.Delivered);
					IEnumerable<PurchasedItem> source2 = value.Where((PurchasedItem it) => !it.Delivered);
					if (source.Any())
					{
						DebugConsole.Log(string.Concat("  Already delivered:\n", string.Concat(source.Select((PurchasedItem it) => $"    - {it.ItemPrefab.Name} (x{it.Quantity})"))));
					}
					if (source2.Any())
					{
						DebugConsole.Log(string.Concat("  Already purchased:\n", string.Concat(from it in source2
							where !it.Delivered
							select $"    - {it.ItemPrefab.Name} (x{it.Quantity})")));
					}
				}
				DebugConsole.Log("  New purchases:");
				foreach (PurchasedItem purchasedItem in dictionary3[key2])
				{
					if (purchasedItem.Delivered)
					{
						continue;
					}
					int num10 = purchasedItem.Quantity;
					if (value != null)
					{
						num10 -= value.Where((PurchasedItem it) => it.DeliverImmediately == purchasedItem.DeliverImmediately && it.ItemPrefab == purchasedItem.ItemPrefab).Sum((PurchasedItem it) => it.Quantity);
					}
					if (num10 > 0)
					{
						DebugConsole.Log($"    - {purchasedItem.ItemPrefab.Name} (x{num10})");
					}
				}
			}
			foreach (Identifier key3 in dictionary4.Keys)
			{
				DebugConsole.Log(string.Concat("Sold items:\n", string.Concat(dictionary4[key3].Select((SoldItem it) => $" - {it.ItemPrefab.Name}"))));
			}
			foreach (KeyValuePair<Identifier, List<PurchasedItem>> item8 in dictionary3)
			{
				Identifier key = item8.Key;
				List<PurchasedItem> value2 = item8.Value;
				foreach (PurchasedItem purchasedItem2 in value2)
				{
					int num11 = purchasedItem2.Quantity;
					if (dictionary6.TryGetValue(key, out var value3))
					{
						PurchasedItem purchasedItem3 = value3.FirstOrDefault((PurchasedItem p) => p.ItemPrefab == purchasedItem2.ItemPrefab && p.DeliverImmediately == purchasedItem2.DeliverImmediately);
						if (purchasedItem3 != null)
						{
							num11 -= purchasedItem3.Quantity;
						}
					}
					int val = map.CurrentLocation.Stores[key].Stock.Find((PurchasedItem s) => s.ItemPrefab == purchasedItem2.ItemPrefab)?.Quantity ?? 0;
					purchasedItem2.Quantity = Math.Min(num11, val);
				}
				CargoManager.PurchaseItems(key, value2, removeFromCrate: false, sender);
			}
			foreach (var (identifier5, list5) in CargoManager.PurchasedItems)
			{
				if (!dictionary6.ContainsKey(identifier5))
				{
					CargoManager.LogNewItemPurchases(identifier5, list5, sender);
					continue;
				}
				List<PurchasedItem> list6 = new List<PurchasedItem>();
				List<PurchasedItem> source3 = dictionary6[identifier5];
				foreach (PurchasedItem item2 in list5)
				{
					PurchasedItem purchasedItem4 = source3.FirstOrDefault((PurchasedItem ppi) => ppi.ItemPrefab == item2.ItemPrefab);
					if (purchasedItem4 == null)
					{
						list6.Add(item2);
					}
					else if (purchasedItem4.Quantity < item2.Quantity)
					{
						list6.Add(new PurchasedItem(item2.ItemPrefab, item2.Quantity - purchasedItem4.Quantity, sender));
					}
				}
				if (list6.Any())
				{
					CargoManager.LogNewItemPurchases(identifier5, list6, sender);
				}
			}
			bool flag4 = CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.SellSubItems);
			if (flag4)
			{
				Dictionary<Identifier, List<PurchasedItem>> dictionary7 = new Dictionary<Identifier, List<PurchasedItem>>(CargoManager.ItemsInSellFromSubCrate);
				foreach (KeyValuePair<Identifier, List<PurchasedItem>> item9 in dictionary7)
				{
					foreach (PurchasedItem item10 in item9.Value.ToList())
					{
						CargoManager.ModifyItemQuantityInSubSellCrate(item9.Key, item10.ItemPrefab, -item10.Quantity, sender);
					}
				}
				foreach (KeyValuePair<Identifier, List<PurchasedItem>> item11 in dictionary2)
				{
					foreach (PurchasedItem item12 in item11.Value.ToList())
					{
						CargoManager.ModifyItemQuantityInSubSellCrate(item11.Key, item12.ItemPrefab, item12.Quantity, sender);
					}
				}
			}
			allowedToSellInventoryItems = CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.SellInventoryItems);
			if (allowedToSellInventoryItems && flag4)
			{
				Dictionary<Identifier, List<SoldItem>> dictionary8 = new Dictionary<Identifier, List<SoldItem>>(CargoManager.SoldItems);
				foreach (KeyValuePair<Identifier, List<SoldItem>> item13 in dictionary8)
				{
					CargoManager.BuyBackSoldItems(item13.Key, item13.Value.ToList(), sender);
				}
				foreach (KeyValuePair<Identifier, List<SoldItem>> item14 in dictionary4)
				{
					CargoManager.SellItems(item14.Key, item14.Value.ToList(), sender);
				}
			}
			else if (allowedToSellInventoryItems || flag4)
			{
				Dictionary<Identifier, List<SoldItem>> dictionary9 = new Dictionary<Identifier, List<SoldItem>>(CargoManager.SoldItems);
				foreach (KeyValuePair<Identifier, List<SoldItem>> item15 in dictionary9)
				{
					item15.Value.RemoveAll(predicate);
					CargoManager.BuyBackSoldItems(item15.Key, item15.Value.ToList(), sender);
				}
				foreach (KeyValuePair<Identifier, List<SoldItem>> item16 in dictionary4)
				{
					item16.Value.RemoveAll(predicate);
				}
				foreach (KeyValuePair<Identifier, List<SoldItem>> item17 in dictionary4)
				{
					CargoManager.SellItems(item17.Key, item17.Value.ToList(), sender);
				}
			}
		}
		if ((!list2.Any() && !list3.Any()) || !HasCampaignInteractionAvailable(sender, InteractionType.Upgrade))
		{
			return;
		}
		ImmutableHashSet<Character> sessionCrewCharacters = GameSession.GetSessionCrewCharacters(CharacterType.Both);
		foreach (var (upgradePrefab3, upgradeCategory3, _) in list2)
		{
			UpgradeManager.TryPurchaseUpgrade(upgradePrefab3, upgradeCategory3, force: false, sender);
			int buyPrice = upgradePrefab3.Price.GetBuyPrice(upgradePrefab3, UpgradeManager.GetUpgradeLevel(upgradePrefab3, upgradeCategory3), base.Map?.CurrentLocation, sessionCrewCharacters);
			int upgradeLevel = UpgradeManager.GetUpgradeLevel(upgradePrefab3, upgradeCategory3);
			GameServer.Log($"SERVER: Purchased level {upgradeLevel} {upgradeCategory3.Identifier}.{upgradePrefab3.Identifier} for {buyPrice}", ServerLog.MessageType.ServerMessage);
		}
		foreach (PurchasedItemSwap item18 in list3)
		{
			if (item18.ItemToInstall == null)
			{
				UpgradeManager.CancelItemSwap(item18.ItemToRemove, force: false, sender);
			}
			else
			{
				UpgradeManager.PurchaseItemSwap(item18.ItemToRemove, item18.ItemToInstall, isNetworkMessage: false, sender);
			}
		}
		foreach (Item item3 in Item.ItemList)
		{
			if (item3.PendingItemSwap != null && !list3.Any((PurchasedItemSwap it) => it.ItemToRemove == item3))
			{
				UpgradeManager.CancelItemSwap(item3);
				item3.PendingItemSwap = null;
			}
		}
		bool predicate(SoldItem soldItem)
		{
			return allowedToSellInventoryItems != (soldItem.Origin == SoldItem.SellOrigin.Character);
		}
	}

	private bool HasCampaignInteractionAvailable(Client sender, InteractionType interactionType)
	{
		if (sender.Character == null || sender.Character.IsIncapacitated)
		{
			return false;
		}
		ServerSettings serverSettings = GameMain.Server?.ServerSettings;
		if (serverSettings != null && serverSettings.AllowRemoteCampaignInteractions)
		{
			return true;
		}
		foreach (Character character in Character.CharacterList)
		{
			if (character.CampaignInteractionType == interactionType && sender.Character.CanInteractWith(character, 250f))
			{
				return true;
			}
		}
		return false;
	}

	public void ServerReadMoney(IReadMessage msg, Client sender)
	{
		NetWalletTransfer transfer = INetSerializableStruct.Read<NetWalletTransfer>(msg);
		if (GameMain.Server == null || transfer.Amount <= 0)
		{
			return;
		}
		if (transfer.Sender.TryUnwrap(out var outValue))
		{
			if (outValue == sender.CharacterID || CampaignMode.AllowedToManageWallets(sender))
			{
				Wallet wallet = GetWalletByID(outValue);
				if (!(wallet is InvalidWallet))
				{
					TransferMoney(wallet);
				}
			}
		}
		else if (!CampaignMode.AllowedToManageWallets(sender))
		{
			if (transfer.Receiver.TryUnwrap(out var outValue2) && outValue2 == sender.CharacterID && transfer.Amount <= GameMain.Server.ServerSettings.MaximumMoneyTransferRequest)
			{
				GameMain.Server.Voting.StartTransferVote(sender, null, transfer.Amount, sender);
				GameServer.Log($"{sender.Name} started a vote to transfer {transfer.Amount} mk from the bank.", ServerLog.MessageType.Money);
			}
		}
		else
		{
			TransferMoney(Bank);
		}
		static Wallet GetWalletByID(ushort id)
		{
			Character character = Character.CharacterList.FirstOrDefault((Character c) => c.ID == id);
			if (character != null)
			{
				return character.Wallet;
			}
			return Wallet.Invalid;
		}
		void TransferMoney(Wallet from)
		{
			if (from.TryDeduct(transfer.Amount))
			{
				if (transfer.Receiver.TryUnwrap(out var outValue3))
				{
					Wallet wallet2 = GetWalletByID(outValue3);
					if (!(wallet2 is InvalidWallet))
					{
						wallet2.Give(transfer.Amount);
						GameServer.Log($"{sender.Name} transferred {transfer.Amount} mk to {wallet2.GetOwnerLogName()} from {from.GetOwnerLogName()}.", ServerLog.MessageType.Money);
					}
				}
				else
				{
					Bank.Give(transfer.Amount);
					GameServer.Log($"{sender.Name} transferred {transfer.Amount} mk to {Bank.GetOwnerLogName()} from {from.GetOwnerLogName()}.", ServerLog.MessageType.Money);
				}
			}
		}
	}

	public void ServerReadRewardDistribution(IReadMessage msg, Client sender)
	{
		NetWalletSetSalaryUpdate netWalletSetSalaryUpdate = INetSerializableStruct.Read<NetWalletSetSalaryUpdate>(msg);
		if (!CampaignMode.AllowedToManageWallets(sender))
		{
			return;
		}
		if (netWalletSetSalaryUpdate.Target.TryUnwrap(out var id))
		{
			Character character = Character.CharacterList.FirstOrDefault((Character c) => c.ID == id);
			character?.Wallet.SetRewardDistribution(netWalletSetSalaryUpdate.NewRewardDistribution);
			GameServer.Log($"{sender.Name} changed the salary of {character?.Name} to {netWalletSetSalaryUpdate.NewRewardDistribution}%.", ServerLog.MessageType.Money);
		}
		else
		{
			Bank.SetRewardDistribution(netWalletSetSalaryUpdate.NewRewardDistribution);
			GameServer.Log($"{sender.Name} changed the default salary to {netWalletSetSalaryUpdate.NewRewardDistribution}%.", ServerLog.MessageType.Money);
		}
	}

	public void ResetSalaries(Client sender)
	{
		if (!CampaignMode.AllowedToManageWallets(sender))
		{
			return;
		}
		foreach (Character sessionCrewCharacter in GameSession.GetSessionCrewCharacters(CharacterType.Player))
		{
			sessionCrewCharacter.Wallet.SetRewardDistribution(Bank.RewardDistribution);
		}
	}

	public void ServerReadCrew(IReadMessage msg, Client sender)
	{
		ushort[] array = null;
		bool[] array2 = null;
		Dictionary<int, BotStatus> dictionary = null;
		bool flag = msg.ReadBoolean();
		if (flag)
		{
			ushort num = msg.ReadUInt16();
			array = new ushort[num];
			array2 = new bool[num];
			for (int i = 0; i < num; i++)
			{
				array[i] = msg.ReadUInt16();
				array2[i] = msg.ReadBoolean();
			}
		}
		bool flag2 = msg.ReadBoolean();
		bool flag3 = msg.ReadBoolean();
		ushort renamedIdentifier = 0;
		string text = null;
		bool flag4 = false;
		if (flag3)
		{
			renamedIdentifier = msg.ReadUInt16();
			text = Client.SanitizeName(msg.ReadString());
			flag4 = msg.ReadBoolean();
			if (!GameMain.Server.IsNameValid(sender, text, renamedIdentifier == sender.CharacterInfo?.ID))
			{
				flag3 = false;
			}
		}
		bool flag5 = msg.ReadBoolean();
		int firedIdentifier = -1;
		if (flag5)
		{
			firedIdentifier = msg.ReadUInt16();
		}
		Location location = map?.CurrentLocation;
		CharacterInfo characterInfo = null;
		(ushort, string) renamedCrewMember = (0, string.Empty);
		if (location != null)
		{
			if (flag5 && CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.ManageHires) && HasCampaignInteractionAvailable(sender, InteractionType.Crew))
			{
				characterInfo = base.CrewManager.GetCharacterInfos(includeReserveBench: true).FirstOrDefault((CharacterInfo info) => info.ID == firedIdentifier);
				if (characterInfo != null)
				{
					Character character = characterInfo.Character;
					if (character == null || character.IsBot)
					{
						base.CrewManager.FireCharacter(characterInfo);
						goto IL_021f;
					}
				}
				DebugConsole.ThrowError($"Tried to fire an invalid character ({firedIdentifier})");
			}
			else
			{
				GameServer.Log(sender.Name + " attempted to fire a character without having access to an appropriate NPC.", ServerLog.MessageType.Error);
			}
			goto IL_021f;
		}
		goto IL_067c;
		IL_042f:
		CharacterInfo characterInfo2;
		string text2 = $"Tried to rename an invalid character ({renamedIdentifier}, {characterInfo2?.Name ?? "null"})";
		DebugConsole.ThrowError(text2);
		GameMain.Server?.SendConsoleMessage(text2, sender, Color.Red);
		goto IL_04b9;
		IL_04b9:
		if (location.HireManager != null && HasCampaignInteractionAvailable(sender, InteractionType.Crew))
		{
			if (flag2)
			{
				foreach (CharacterInfo pendingHire in location.HireManager.PendingHires)
				{
					TryHireCharacter(location, pendingHire, takeMoney: true, sender);
				}
			}
			if (flag)
			{
				List<CharacterInfo> list = new List<CharacterInfo>();
				int num2 = 0;
				ushort[] array3 = array;
				foreach (ushort identifier in array3)
				{
					CharacterInfo characterInfo3 = location.GetHireableCharacters().FirstOrDefault((CharacterInfo info) => info.ID == identifier);
					if (characterInfo3 == null)
					{
						DebugConsole.ThrowError($"Tried to add a character that doesn't exist ({identifier}) to pending hires");
					}
					else
					{
						characterInfo3.BotStatus = (array2[num2++] ? BotStatus.PendingHireToReserveBench : BotStatus.PendingHireToActiveService);
						if (characterInfo3.BotStatus != BotStatus.PendingHireToActiveService || list.Count((CharacterInfo ci) => ci.BotStatus == BotStatus.PendingHireToActiveService) + base.CrewManager.GetCharacterInfos().Count() < 16)
						{
							list.Add(characterInfo3);
						}
					}
				}
				location.HireManager.PendingHires = list;
			}
			location.HireManager.AvailableCharacters.ForEachMod(delegate(CharacterInfo info)
			{
				if (!location.HireManager.PendingHires.Contains(info))
				{
					location.HireManager.RenameCharacter(info, info.OriginalName);
				}
			});
		}
		else
		{
			GameServer.Log(sender.Name + " attempted to hire characters without having access to an appropriate NPC.", ServerLog.MessageType.Error);
		}
		goto IL_067c;
		IL_067c:
		if (flag3 && flag4)
		{
			SendCrewState(renamedCrewMember, characterInfo);
			return;
		}
		CharacterInfo firedCharacter = characterInfo;
		SendCrewState(default((ushort, string)), firedCharacter);
		return;
		IL_021f:
		if (flag3)
		{
			characterInfo2 = null;
			if (CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.ManageHires))
			{
				if (flag4 && base.CrewManager != null)
				{
					characterInfo2 = base.CrewManager.GetCharacterInfos(includeReserveBench: true).FirstOrDefault((CharacterInfo info) => info.ID == renamedIdentifier);
				}
				else if (!flag4 && location.HireManager != null)
				{
					characterInfo2 = location.HireManager.AvailableCharacters.FirstOrDefault((CharacterInfo info) => info.ID == renamedIdentifier);
				}
				if (characterInfo2 != null && characterInfo2 != sender.CharacterInfo && !HasCampaignInteractionAvailable(sender, InteractionType.Crew))
				{
					GameServer.Log(sender.Name + " attempted to rename a character without having access to an appropriate NPC.", ServerLog.MessageType.Error);
					characterInfo2 = null;
				}
			}
			else if (characterInfo2 == null && renamedIdentifier == sender.CharacterInfo?.ID)
			{
				characterInfo2 = sender.CharacterInfo;
			}
			if (characterInfo2 == null)
			{
				goto IL_042f;
			}
			if (characterInfo2.Character != null)
			{
				Character character2 = characterInfo2.Character;
				if ((character2 == null || !character2.IsBot) && (!characterInfo2.RenamingEnabled || characterInfo2 != sender.CharacterInfo))
				{
					goto IL_042f;
				}
			}
			GameServer.Log($"{sender.Name} renamed the character \"{characterInfo2.Name}\" as \"{text}\".", ServerLog.MessageType.ServerMessage);
			if (flag4)
			{
				base.CrewManager.RenameCharacter(characterInfo2, text);
				if (characterInfo2 == sender.CharacterInfo)
				{
					characterInfo2.RenamingEnabled = false;
				}
			}
			else
			{
				location.HireManager.RenameCharacter(characterInfo2, text);
			}
			renamedCrewMember = (characterInfo2.ID, text);
		}
		goto IL_04b9;
	}

	public void SendCrewState((ushort id, string newName) renamedCrewMember = default((ushort id, string newName)), CharacterInfo firedCharacter = null, bool createNotification = true)
	{
		List<CharacterInfo> list = new List<CharacterInfo>();
		List<CharacterInfo> list2 = new List<CharacterInfo>();
		if (map.CurrentLocation != null && map.CurrentLocation.Type.HasHireableCharacters)
		{
			list = map.CurrentLocation.GetHireableCharacters().ToList();
			list2 = map.CurrentLocation?.HireManager.PendingHires;
		}
		foreach (Client connectedClient in GameMain.Server.ConnectedClients)
		{
			IWriteMessage writeMessage = new WriteOnlyMessage();
			writeMessage.WriteByte(23);
			writeMessage.WriteBoolean(createNotification);
			writeMessage.WriteUInt16((ushort)list.Count);
			foreach (CharacterInfo item in list)
			{
				item.ServerWrite(writeMessage);
				writeMessage.WriteInt32(item.Salary);
			}
			writeMessage.WriteUInt16((ushort)list2.Count);
			foreach (CharacterInfo item2 in list2)
			{
				writeMessage.WriteUInt16(item2.ID);
				writeMessage.WriteBoolean(item2.BotStatus == BotStatus.PendingHireToReserveBench);
			}
			IEnumerable<CharacterInfo> characterInfos = base.CrewManager.GetCharacterInfos();
			writeMessage.WriteUInt16((ushort)characterInfos.Count());
			foreach (CharacterInfo item3 in characterInfos)
			{
				item3.ServerWrite(writeMessage);
			}
			IEnumerable<CharacterInfo> reserveBenchInfos = base.CrewManager.GetReserveBenchInfos();
			writeMessage.WriteUInt16((ushort)reserveBenchInfos.Count());
			foreach (CharacterInfo item4 in reserveBenchInfos)
			{
				item4.ServerWrite(writeMessage);
			}
			bool flag = renamedCrewMember.id > 0 && !string.IsNullOrEmpty(renamedCrewMember.newName);
			writeMessage.WriteBoolean(flag);
			if (flag)
			{
				writeMessage.WriteUInt16(renamedCrewMember.id);
				writeMessage.WriteString(renamedCrewMember.newName);
			}
			writeMessage.WriteBoolean(firedCharacter != null);
			if (firedCharacter != null)
			{
				writeMessage.WriteUInt16(firedCharacter.ID);
			}
			GameMain.Server.ServerPeer.Send(writeMessage, connectedClient.Connection, DeliveryMethod.Reliable);
		}
	}

	public override bool TryPurchase(Client client, int price)
	{
		if (client != null && !GameMain.Server.ConnectedClients.Contains(client))
		{
			return false;
		}
		if (price == 0)
		{
			return true;
		}
		Wallet wallet = GetWallet(client);
		if (!CampaignMode.AllowedToManageWallets(client))
		{
			return wallet.TryDeduct(price);
		}
		int balance = wallet.Balance;
		if (balance >= price)
		{
			return wallet.TryDeduct(price);
		}
		if (balance + Bank.Balance >= price)
		{
			int price2 = price - balance;
			if (balance > 0)
			{
				wallet.Deduct(balance);
			}
			Bank.Deduct(price2);
			return true;
		}
		return false;
	}

	public override int GetBalance(Client client = null)
	{
		if (client == null)
		{
			return 0;
		}
		Wallet wallet = GetWallet(client);
		if (!CampaignMode.AllowedToManageWallets(client))
		{
			return wallet.Balance;
		}
		return wallet.Balance + Bank.Balance;
	}

	public override void Save(XElement element, bool isSavingOnLoading)
	{
		element.Add(new XAttribute("campaignid", CampaignID));
		XElement xElement = new XElement("MultiPlayerCampaign", new XAttribute("purchasedlostshuttles", PurchasedLostShuttlesInLatestSave), new XAttribute("purchasedhullrepairs", PurchasedHullRepairsInLatestSave), new XAttribute("purchaseditemrepairs", PurchasedItemRepairsInLatestSave), new XAttribute("cheatsenabled", CheatsEnabled));
		DebugConsole.NewMessage("Saved PurchasedHullRepairs: " + PurchasedHullRepairs + " (in last save " + PurchasedHullRepairsInLatestSave + ")", Color.Magenta);
		xElement.Add(Settings.Save());
		xElement.Add(SaveStats());
		TraitorManager traitorManager = GameMain.Server?.TraitorManager;
		if (traitorManager != null)
		{
			xElement.Add(traitorManager.Save());
		}
		xElement.Add(Bank.Save());
		if (GameMain.GameSession?.EventManager != null)
		{
			xElement.Add(GameMain.GameSession?.EventManager.Save());
		}
		foreach (var (characterTeamType, identifier) in GameMain.GameSession.UnlockedRecipes)
		{
			xElement.Add(new XElement("unlockedrecipe", new XAttribute("identifier", identifier), new XAttribute("team", characterTeamType)));
		}
		CampaignMetadata?.Save(xElement);
		base.Map.Save(xElement);
		CargoManager?.SavePurchasedItems(xElement);
		UpgradeManager?.Save(xElement);
		if (petsElement != null)
		{
			xElement.Add(petsElement);
		}
		XElement xElement2 = base.CrewManager.SaveMultiplayer(xElement);
		if (base.ActiveOrdersElement != null)
		{
			xElement2.Add(base.ActiveOrdersElement);
		}
		XElement xElement3 = new XElement("SavedExperiencePoints");
		foreach (SavedExperiencePoints savedExperiencePoint in savedExperiencePoints)
		{
			xElement3.Add(new XElement("Point", new XAttribute("accountid", savedExperiencePoint.AccountId.TryUnwrap(out AccountId outValue) ? outValue.StringRepresentation : ""), new XAttribute("address", savedExperiencePoint.Address.StringRepresentation), new XAttribute("points", savedExperiencePoint.ExperiencePoints)));
		}
		element.Add(xElement);
		string text = (isSavingOnLoading ? GetCharacterDataPathForLoading() : GetCharacterDataPathForSaving());
		XDocument xDocument = new XDocument(new XElement("CharacterData"));
		foreach (CharacterCampaignData characterDatum in characterData)
		{
			xDocument.Root.Add(characterDatum.Save());
		}
		try
		{
			SaveUtil.DeleteIfExists(text);
			xDocument.SaveSafe(text);
		}
		catch (Exception e)
		{
			DebugConsole.ThrowError("Saving multiplayer campaign characters to \"" + text + "\" failed!", e);
		}
		lastSaveID++;
		DebugConsole.Log("Campaign saved, save ID " + lastSaveID);
	}

	public void SaveSingleCharacter(CharacterCampaignData newData, bool skipBackup = false)
	{
		string characterDataPathForSaving = GetCharacterDataPathForSaving();
		if (!File.Exists(characterDataPathForSaving))
		{
			DebugConsole.ThrowError("Failed to load the character data for the campaign. Could not find the file \"" + characterDataPathForSaving + "\".");
			return;
		}
		XDocument xDocument = XMLExtensions.TryLoadXml(characterDataPathForSaving);
		if (xDocument?.Root == null)
		{
			return;
		}
		XElement xElement = xDocument.Root.Elements().FirstOrDefault((XElement subElement) => new CharacterCampaignData(subElement).IsDuplicate(newData));
		if (xElement != null)
		{
			if (!skipBackup)
			{
				replacedCharacterDataBackup.Add(new CharacterCampaignData(xElement));
			}
			xElement.Remove();
		}
		xDocument.Root.Add(newData.Save());
		try
		{
			xDocument.SaveSafe(characterDataPathForSaving);
		}
		catch (Exception e)
		{
			DebugConsole.ThrowError("Saving multiplayer campaign characters to \"" + characterDataPathForSaving + "\" failed!", e);
		}
	}

	public CharacterCampaignData RestoreSingleCharacterFromBackup(Client client)
	{
		CharacterCampaignData characterCampaignData = replacedCharacterDataBackup.Find((CharacterCampaignData cd) => cd.MatchesClient(client));
		if (characterCampaignData != null)
		{
			replacedCharacterDataBackup.Remove(characterCampaignData);
			return characterCampaignData;
		}
		return null;
	}

	public ushort GetLastUpdateIdForFlag(NetFlags flag)
	{
		if (!ValidateFlag(flag))
		{
			return 0;
		}
		return lastUpdateID[flag];
	}

	public void SetLastUpdateIdForFlag(NetFlags flag, ushort id)
	{
		if (ValidateFlag(flag))
		{
			lastUpdateID[flag] = id;
		}
	}

	public void IncrementLastUpdateIdForFlag(NetFlags flag)
	{
		if (ValidateFlag(flag))
		{
			if (!lastUpdateID.ContainsKey(flag))
			{
				lastUpdateID[flag] = 0;
			}
			lastUpdateID[flag]++;
		}
	}

	public void IncrementAllLastUpdateIds()
	{
		foreach (NetFlags value in Enum.GetValues(typeof(NetFlags)))
		{
			if (!lastUpdateID.ContainsKey(value))
			{
				lastUpdateID[value] = 0;
			}
			lastUpdateID[value]++;
		}
	}

	private static bool ValidateFlag(NetFlags flag)
	{
		if (MathHelper.IsPowerOfTwo((int)flag))
		{
			return true;
		}
		return false;
	}

	private MultiPlayerCampaign(CampaignSettings settings)
		: base(GameModePreset.MultiPlayerCampaign, settings)
	{
		currentCampaignID++;
		lastUpdateID = new Dictionary<NetFlags, ushort>();
		foreach (NetFlags value in Enum.GetValues(typeof(NetFlags)))
		{
			lastUpdateID[value] = 1;
		}
		CampaignID = currentCampaignID;
		UpgradeManager = new UpgradeManager(this);
		InitFactions();
	}

	public static MultiPlayerCampaign StartNew(string mapSeed, CampaignSettings settings)
	{
		MultiPlayerCampaign multiPlayerCampaign = new MultiPlayerCampaign(settings);
		if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer)
		{
			multiPlayerCampaign.map = new Map(multiPlayerCampaign, mapSeed);
		}
		multiPlayerCampaign.InitProjSpecific();
		return multiPlayerCampaign;
	}

	public static MultiPlayerCampaign LoadNew(XElement element)
	{
		MultiPlayerCampaign multiPlayerCampaign = new MultiPlayerCampaign(CampaignSettings.Empty);
		multiPlayerCampaign.Load(element);
		multiPlayerCampaign.InitProjSpecific();
		multiPlayerCampaign.IsFirstRound = false;
		return multiPlayerCampaign;
	}

	private void InitProjSpecific()
	{
		Identifier identifier = "MultiPlayerCampaign".ToIdentifier();
		CargoManager.OnItemsInBuyCrateChanged.RegisterOverwriteExisting(identifier, delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.ItemsInBuyCrate);
		});
		CargoManager.OnPurchasedItemsChanged.RegisterOverwriteExisting(identifier, delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.PurchasedItems);
		});
		CargoManager.OnSoldItemsChanged.RegisterOverwriteExisting(identifier, delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.SoldItems);
		});
		UpgradeManager.OnUpgradesChanged.RegisterOverwriteExisting(identifier, delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.UpgradeManager);
		});
		Reputation.OnAnyReputationValueChanged.RegisterOverwriteExisting(identifier, delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.Reputation);
		});
		base.Map.OnLocationSelected = delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.MapAndMissions);
		};
		base.Map.OnMissionsSelected = delegate
		{
			IncrementLastUpdateIdForFlag(NetFlags.MapAndMissions);
		};
		LastSaveID++;
	}

	public static string GetCharacterDataSavePath(string loadPath)
	{
		string directoryName = Path.GetDirectoryName(loadPath);
		string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(loadPath);
		if (CampaignDataPath.IsBackupPath(loadPath, out var foundIndex))
		{
			string fileNameWithoutExtension2 = Path.GetFileNameWithoutExtension(fileNameWithoutExtension);
			return Path.Combine(directoryName, $"{fileNameWithoutExtension2}_CharacterData{".xml.bk"}{foundIndex}");
		}
		return Path.Combine(directoryName, fileNameWithoutExtension + "_CharacterData.xml");
	}

	public static string GetCharacterDataPathForLoading()
	{
		return GetCharacterDataSavePath(GameMain.GameSession.DataPath.LoadPath);
	}

	public static string GetCharacterDataPathForSaving()
	{
		return GetCharacterDataSavePath(GameMain.GameSession.DataPath.SavePath);
	}

	private void Load(XElement element)
	{
		LoadSaveSharedSingleAndMultiplayer(element);
		foreach (XElement item in element.Elements())
		{
			switch (item.Name.ToString().ToLowerInvariant())
			{
			case "campaignsettings":
				Settings = new CampaignSettings(item);
				break;
			case "map":
				if (map == null)
				{
					map = Map.Load(this, item);
				}
				else
				{
					map.LoadState(this, item, LastSaveID > 0);
				}
				break;
			case "metadata":
			{
				Dictionary<Faction, float> dictionary = base.Factions.ToDictionary((Faction k) => k, (Faction v) => v.Reputation.Value);
				CampaignMetadata.Load(item);
				foreach (Faction faction in base.Factions)
				{
					if (!MathUtils.NearlyEqual(dictionary[faction], faction.Reputation.Value))
					{
						faction.Reputation.OnReputationValueChanged?.Invoke(faction.Reputation);
						Reputation.OnAnyReputationValueChanged.Invoke(faction.Reputation);
					}
				}
				break;
			}
			case "bots":
				if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer)
				{
					base.CrewManager.HasBots = item.GetAttributeBool("hasbots", defaultValue: false);
					base.CrewManager.AddCharacterElements(item);
					base.ActiveOrdersElement = item.GetChildElement("activeorders");
				}
				break;
			case "traitormanager":
				GameMain.Server?.TraitorManager?.Load(item);
				break;
			case "savedexperiencepoints":
				foreach (XElement item2 in item.Elements())
				{
					savedExperiencePoints.Add(new SavedExperiencePoints(item2));
				}
				break;
			}
		}
		if (UpgradeManager == null)
		{
			UpgradeManager = new UpgradeManager(this);
		}
		characterData.Clear();
		string characterDataPathForLoading = GetCharacterDataPathForLoading();
		if (!File.Exists(characterDataPathForLoading))
		{
			DebugConsole.ThrowError("Failed to load the character data for the campaign. Could not find the file \"" + characterDataPathForLoading + "\".");
			return;
		}
		XDocument xDocument = XMLExtensions.TryLoadXml(characterDataPathForLoading);
		if (xDocument?.Root == null)
		{
			return;
		}
		foreach (XElement item3 in xDocument.Root.Elements())
		{
			characterData.Add(new CharacterCampaignData(item3));
		}
	}

	public static List<SubmarineInfo> GetCampaignSubs()
	{
		IEnumerable<SubmarineInfo> savedSubmarines = SubmarineInfo.SavedSubmarines;
		List<SubmarineInfo> list = savedSubmarines.Where((SubmarineInfo s) => s.IsCampaignCompatible && isSubmarineVisible(s)).ToList();
		if (!list.Any())
		{
			list.AddRange(savedSubmarines.Where(isSubmarineVisible));
		}
		if (!list.Any())
		{
			list.Add(GameMain.NetLobbyScreen.SelectedSub);
		}
		return list;
		static bool isSubmarineVisible(SubmarineInfo s)
		{
			return !GameMain.NetworkMember.ServerSettings.HiddenSubs.Any((string h) => s.Name.Equals(h, StringComparison.OrdinalIgnoreCase));
		}
	}

	private static void WriteItems(IWriteMessage msg, Dictionary<Identifier, List<PurchasedItem>> purchasedItems)
	{
		msg.WriteByte((byte)purchasedItems.Count);
		foreach (KeyValuePair<Identifier, List<PurchasedItem>> purchasedItem in purchasedItems)
		{
			msg.WriteIdentifier(purchasedItem.Key);
			msg.WriteUInt16((ushort)purchasedItem.Value.Count);
			foreach (PurchasedItem item in purchasedItem.Value)
			{
				msg.WriteIdentifier(item.ItemPrefabIdentifier);
				msg.WriteBoolean(item.DeliverImmediately);
				msg.WriteRangedInteger(item.Quantity, 0, 100);
			}
		}
	}

	private static Dictionary<Identifier, List<PurchasedItem>> ReadPurchasedItems(IReadMessage msg, Client sender)
	{
		Dictionary<Identifier, List<PurchasedItem>> dictionary = new Dictionary<Identifier, List<PurchasedItem>>();
		byte b = msg.ReadByte();
		for (int i = 0; i < b; i++)
		{
			Identifier key = msg.ReadIdentifier();
			dictionary.Add(key, new List<PurchasedItem>());
			ushort num = msg.ReadUInt16();
			for (int j = 0; j < num; j++)
			{
				Identifier itemPrefabId = msg.ReadIdentifier();
				bool deliverImmediately = msg.ReadBoolean();
				if (!CampaignMode.AllowImmediateItemDelivery(sender))
				{
					deliverImmediately = false;
				}
				int quantity = msg.ReadRangedInteger(0, 100);
				dictionary[key].Add(new PurchasedItem(itemPrefabId, quantity, sender)
				{
					DeliverImmediately = deliverImmediately
				});
			}
		}
		return dictionary;
	}

	private static void WriteItems(IWriteMessage msg, Dictionary<Identifier, List<SoldItem>> soldItems)
	{
		msg.WriteByte((byte)soldItems.Count);
		foreach (KeyValuePair<Identifier, List<SoldItem>> soldItem in soldItems)
		{
			msg.WriteIdentifier(soldItem.Key);
			msg.WriteUInt16((ushort)soldItem.Value.Count);
			foreach (SoldItem item in soldItem.Value)
			{
				msg.WriteIdentifier(item.ItemPrefab.Identifier);
				msg.WriteUInt16(item.ID);
				msg.WriteBoolean(item.Removed);
				msg.WriteByte(item.SellerID);
				msg.WriteByte((byte)item.Origin);
			}
		}
	}

	private static Dictionary<Identifier, List<SoldItem>> ReadSoldItems(IReadMessage msg)
	{
		Dictionary<Identifier, List<SoldItem>> dictionary = new Dictionary<Identifier, List<SoldItem>>();
		byte b = msg.ReadByte();
		for (int i = 0; i < b; i++)
		{
			Identifier key = msg.ReadIdentifier();
			dictionary.Add(key, new List<SoldItem>());
			ushort num = msg.ReadUInt16();
			for (int j = 0; j < num; j++)
			{
				Identifier identifier = msg.ReadIdentifier();
				ushort id = msg.ReadUInt16();
				bool removed = msg.ReadBoolean();
				byte sellerId = msg.ReadByte();
				byte origin = msg.ReadByte();
				dictionary[key].Add(new SoldItem(ItemPrefab.Prefabs[identifier], id, removed, sellerId, (SoldItem.SellOrigin)origin));
			}
		}
		return dictionary;
	}
}
You are not using the latest version of the tool, please update.
Latest version is '11.1.0.9782' (yours is '9.1.0.7988')
