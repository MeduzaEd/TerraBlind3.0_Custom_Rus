using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
	public class AgentNetwork : ModSystem
	{
		enum Message : byte { Register, Request, Execute, Result, Reply, Unregister }
		static readonly Dictionary<int, int> Owners = new();
		static readonly HashSet<int> PendingDefaultOwners = new();
		const string DefaultOwnerName = "Reisenberg";
		static bool _registered;
		static int _owner = -1;
		public static int OwnerPlayer => _owner;
		static string _lastStatus = "";
		static uint _lastSent;
		static bool _awaitingReply;
		static uint _requestTick;

		static void Log(string text)
		{
			AiLog.Info(AiLogCategory.Network, text);
			ModContent.GetInstance<TerraBlind>()?.Logger.Info("[AI:NETWORK] " + text);
		}

		public static bool CanAutomate => !Main.dedServ
			&& (Main.netMode == NetmodeID.SinglePlayer || Config.I?.AiClient == true);

		static ModPacket Packet(Message type)
		{
			var packet = ModContent.GetInstance<TerraBlind>().GetPacket();
			packet.Write((byte)type);
			return packet;
		}

		public override void OnWorldLoad() => Reset();
		public override void OnWorldUnload()
		{
			if (CanAutomate) Run("stop", "world_unload");
			Reset();
		}

		static void Reset()
		{
			Owners.Clear();
			PendingDefaultOwners.Clear();
			_registered = false;
			_owner = -1;
			_lastStatus = "";
			_lastSent = 0;
			_awaitingReply = false;
		}

		public static void Disconnect(int player)
		{
			if (Main.netMode != NetmodeID.Server)
			{
				CompanionFollow.HandlePlayerDisconnect(player);
				return;
			}
			Owners.Remove(player);
			PendingDefaultOwners.Remove(player);
			foreach (int bot in new List<int>(Owners.Keys))
			{
				if (Owners[bot] == player)
				{
					Owners[bot] = -1;
					PendingDefaultOwners.Add(bot);
					Execute(bot, -1, "stop");
					Log($"disconnect owner={player} -> stopped bot={bot}");
				}
			}
		}

		public override void PostUpdateEverything()
		{
			if (Main.netMode == NetmodeID.Server)
			{
				foreach (int bot in new List<int>(Owners.Keys))
				{
					if (!Main.player[bot].active)
					{
						Owners.Remove(bot);
						PendingDefaultOwners.Remove(bot);
						continue;
					}
					int owner = Owners[bot];
					if (owner >= 0 && !Main.player[owner].active)
					{
						Owners[bot] = -1;
						PendingDefaultOwners.Add(bot);
						Execute(bot, -1, "stop");
					}
					TryDefaultOwner(bot);
				}
				return;
			}
			if (Main.netMode != NetmodeID.MultiplayerClient || !Main.LocalPlayer.active) return;
			if (_awaitingReply && Main.GameUpdateCount - _requestTick >= 600)
			{
				_awaitingReply = false;
				Log("reply timeout");
				AgentChat.Display("Запрос ИИ отправлен, но сервер не ответил за 10 секунд. Проверь журналы обеих сторон: [AI:NETWORK].");
			}
			if (Config.I?.AiClient != true)
			{
				if (_registered)
				{
					Run("stop", "ai_client_disabled");
					Packet(Message.Unregister).Send();
					_registered = false;
					_owner = -1;
					_lastStatus = "";
					_lastSent = 0;
				}
				return;
			}
			if (!_registered)
			{
				Log($"register player={Main.myPlayer}");
				Packet(Message.Register).Send();
				_registered = true;
			}
			if (_owner < 0 || Main.GameUpdateCount - _lastSent < 60) return;
			string status = Status();
			if (status == _lastStatus) return;
			_lastStatus = status;
			_lastSent = Main.GameUpdateCount;
			Report(status);
		}

		static void TryDefaultOwner(int bot)
		{
			if (!PendingDefaultOwners.Contains(bot) || Owners[bot] >= 0) return;
			for (int player = 0; player < Main.maxPlayers; player++)
			{
				if (player == bot || !Main.player[player].active || Main.player[player].name != DefaultOwnerName) continue;
				Owners[bot] = player;
				PendingDefaultOwners.Remove(bot);
				CompanionPermissions.SetOwner(bot, player);
				Log($"default owner bot={bot} owner={player} name={DefaultOwnerName}");
				Execute(bot, player, "status");
				return;
			}
		}

		static string Status()
			=> $"fair_play={(Config.I?.EnableFairPlay != false ? "вкл" : "выкл")}; "
			+ $"решение={CompanionDecisionLoop.LastDecisionSummary}; "
			+ $"{CompanionFollow.StatusText()}; "
			+ $"{CompanionExecutor.StatusText()}; "
			+ $"задача={CompanionTasks.Current?.Type.ToString() ?? "нет"}; "
			+ $"сценарий={StartRun.Phase}/{StartRun.Outcome}; "
			+ $"навигация={RecedingNav.Active}/{RecedingNav.LastStop}; "
			+ $"атака={Combat.Enabled}; уклонение={Dodge.Enabled}";

		public static void Request(int bot, string command)
		{
			Log($"request player={Main.myPlayer} bot={bot} action={command.Split(' ')[0]}");
			var packet = Packet(Message.Request);
			packet.Write(bot);
			packet.Write(command);
			packet.Send();
			_requestTick = Main.GameUpdateCount;
			_awaitingReply = true;
			AgentChat.Display(command == "list" ? "Запрашиваю список ИИ-игроков у сервера…" : "Запрос ИИ отправлен на сервер.");
		}

		static void Execute(int bot, int owner, string command)
		{
			var packet = Packet(Message.Execute);
			packet.Write(owner);
			packet.Write(command);
			packet.Send(bot);
		}

		static void Reply(int player, string text)
		{
			Log($"reply to={player} chars={text.Length}");
			var packet = Packet(Message.Reply);
			packet.Write(text);
			packet.Send(player);
		}

		static void Report(string text)
		{
			var packet = Packet(Message.Result);
			packet.Write(text);
			packet.Send();
		}

		public static bool RelayAgentReply(string text)
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || Config.I?.AiClient != true || _owner < 0) return false;
			for (int offset = 0; offset < text.Length; offset += 900)
				Report(text.Substring(offset, Math.Min(900, text.Length - offset)));
			return true;
		}

		public static void Receive(BinaryReader reader, int sender)
		{
			var type = (Message)reader.ReadByte();
			if (type != Message.Result) Log($"receive mode={Main.netMode} sender={sender} type={type}");
			if (Main.netMode == NetmodeID.Server)
			{
				HandleServerMessage(reader, sender, type);
				return;
			}
			if (Main.netMode != NetmodeID.MultiplayerClient) return;
			if (type == Message.Reply)
			{
				_awaitingReply = false;
				AgentChat.Display(reader.ReadString());
			}
			if (type == Message.Execute && Config.I?.AiClient == true)
			{
				_owner = reader.ReadInt32();
				string command = reader.ReadString();
				string issuer = (_owner >= 0 && _owner < Main.maxPlayers && Main.player[_owner].active)
					? Main.player[_owner].name
					: "server";
				Report(Run(command, issuer));
			}
		}

		static void HandleServerMessage(BinaryReader reader, int sender, Message type)
		{
			if (sender < 0 || sender >= Main.maxPlayers || !Main.player[sender].active)
			{
				Log($"reject inactive sender={sender}");
				return;
			}
			if (type == Message.Register)
			{
				if (Owners.TryAdd(sender, -1)) PendingDefaultOwners.Add(sender);
				TryDefaultOwner(sender);
				return;
			}
			if (type == Message.Unregister)
			{
				PendingDefaultOwners.Remove(sender);
				if (Owners.Remove(sender, out int previousOwner) && previousOwner >= 0)
					Reply(previousOwner, $"AI[{sender}] Режим ИИ выключен, привязка снята.");
				return;
			}
			if (type == Message.Result)
			{
				string result = reader.ReadString();
				if (result.Length <= 1024 && Owners.TryGetValue(sender, out int owner) && owner >= 0)
					Reply(owner, $"AI[{sender}] {result}");
				return;
			}
			if (type != Message.Request) return;

			int bot = reader.ReadInt32();
			string command = reader.ReadString();
			if (command.Length > 4000) return;

			string[] args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (args.Length == 0) return;
			string sub = args[0].ToLowerInvariant();

			if (sub == "list")
			{
				var bots = new List<string>();
				foreach (var pair in Owners)
					if (Main.player[pair.Key].active)
						bots.Add($"{pair.Key}:{Main.player[pair.Key].name} владелец={pair.Value}");
				Reply(sender, bots.Count == 0 ? "Нет подключённых ИИ." : string.Join("; ", bots));
				return;
			}

			if (bot == sender || !Owners.TryGetValue(bot, out int currentOwner) || !Main.player[bot].active)
			{
				Reply(sender, "Указанный ИИ не в сети. Сначала используй /ai list.");
				return;
			}

			if (sub == "bind")
			{
				if (currentOwner == -1)
				{
					Owners[bot] = sender;
					PendingDefaultOwners.Remove(bot);
					CompanionPermissions.SetOwner(bot, sender);
					Reply(sender, $"Ты назначен владельцем ИИ[{bot}] ({Main.player[bot].name}).");
					Execute(bot, sender, "status");
				}
				else
				{
					Reply(sender, currentOwner == sender
						? "Этот ИИ уже привязан к тебе."
						: "Этот ИИ уже имеет другого владельца.");
				}
				return;
			}

			if (sub == "permissions")
			{
				Reply(sender, CompanionPermissions.FormatPermissions(bot, currentOwner));
				return;
			}

			if (sub == "allow" || sub == "deny")
			{
				var role = CompanionPermissions.GetRole(bot, sender, currentOwner);
				if (role != CompanionRole.Owner)
				{
					Reply(sender, "Только владелец ИИ может изменять права доступа.");
					return;
				}
				if (args.Length < 2)
				{
					Reply(sender, $"Использование: /ai {bot} {sub} <имя игрока>");
					return;
				}
				string targetPlayer = string.Join(" ", args, 1, args.Length - 1);
				var newRole = sub == "allow" ? CompanionRole.Trusted : CompanionRole.Denied;
				CompanionPermissions.SetPlayerRole(bot, targetPlayer, newRole, null, out string permMsg);
				Reply(sender, permMsg);
				return;
			}

			if (sub == "unbind")
			{
				var role = CompanionPermissions.GetRole(bot, sender, currentOwner);
				if (role != CompanionRole.Owner)
				{
					Reply(sender, "Только владелец может снять привязку ИИ.");
					return;
				}
				PendingDefaultOwners.Remove(bot);
				Owners[bot] = -1;
				CompanionPermissions.ClearOwner(bot);
				Execute(bot, -1, "stop");
				Reply(sender, "Привязка снята, ИИ остановлен.");
				return;
			}

			// Серверно-авторитетная проверка прав для остальных команд управления ИИ.
			if (sub != "status" && sub != "tasks")
			{
				var requiredPerm = CompanionPermissions.RequiredFlagForCommand(sub);
				if (!CompanionPermissions.HasPermission(bot, sender, currentOwner, requiredPerm, out string denyReason))
				{
					Reply(sender, denyReason);
					return;
				}
			}

			Execute(bot, sender, command);
		}

		internal static string Run(string command, string issuedBy = "local")
		{
			string[] args = (command ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (args.Length == 0) return "Пустая команда.";
			string sub = args[0].ToLowerInvariant();
			switch (sub)
			{
				case "status":
					return Status();
				case "tasks":
					return CompanionTasks.FormatSummary();
				case "permissions":
					return CompanionPermissions.FormatPermissions(Main.myPlayer, _owner >= 0 ? _owner : Main.myPlayer);
				case "allow":
				case "deny":
					if (args.Length < 2) return $"Использование: {sub} <имя игрока>";
					string targetPermName = string.Join(" ", args, 1, args.Length - 1);
					CompanionPermissions.SetPlayerRole(Main.myPlayer, targetPermName,
						sub == "allow" ? CompanionRole.Trusted : CompanionRole.Denied, null, out string permMsg);
					return permMsg;
				case "follow":
					if (args.Length < 2) return "Использование: follow <имя игрока>";
					string followTarget = string.Join(" ", args, 1, args.Length - 1);
					if (CompanionFollow.StartFollow(followTarget, assist: false, out string followMsg))
						CompanionTasks.Enqueue(CompanionTaskType.FollowPlayer, $"Следуй за {followTarget}", followTarget, 0, issuedBy);
					return followMsg;
				case "assist":
					if (args.Length < 2) return "Использование: assist <имя игрока>";
					string assistTarget = string.Join(" ", args, 1, args.Length - 1);
					if (CompanionFollow.StartFollow(assistTarget, assist: true, out string assistMsg))
						CompanionTasks.Enqueue(CompanionTaskType.AssistPlayer, $"Помогай игроку {assistTarget}", assistTarget, 0, issuedBy);
					return assistMsg;
				case "stay":
					CompanionExecutor.Stop("Команда stay");
					CompanionFollow.Stop("Команда stay");
					RecedingNav.Stop();
					CompanionTasks.Enqueue(CompanionTaskType.Stay, "Оставайся на месте", issuedBy: issuedBy);
					return "Остаюсь на текущей позиции.";
				case "pause":
					bool paused = CompanionTasks.PauseCurrent($"Пауза от {issuedBy}");
					return paused ? "Текущая задача поставлена на паузу." : "Нет активной задачи для паузы.";
				case "resume":
					if (CompanionTasks.ResumeNext(out var resumed) && resumed != null)
					{
						CompanionDecisionLoop.SignalUrgentEvent("resume");
						return $"Возобновлена задача: {resumed.Summary()}";
					}
					return "Нет задач для возобновления.";
				case "task":
					if (args.Length < 2) return "Использование: task <wood|stone|explore|текст> [количество]";
					if (args.Length >= 3 && int.TryParse(args[2], out int amount) && amount > 0)
					{
						string res = args[1].ToLowerInvariant();
						if (res is "wood" or "дерево" or "древесина")
						{
							if (CompanionExecutor.StartGatherWood(amount, out string woodMsg))
								CompanionTasks.ParseResourceTask(args[1], amount, issuedBy);
							return woodMsg;
						}
						if (res is "stone" or "камень")
						{
							if (CompanionExecutor.StartGatherStone(amount, out string stoneMsg))
								CompanionTasks.ParseResourceTask(args[1], amount, issuedBy);
							return stoneMsg;
						}
						var task = CompanionTasks.ParseResourceTask(args[1], amount, issuedBy);
						if (task != null) NativeAgent.Submit(task.RawCommand);
						return task != null ? $"Задача поставлена: {task.Summary()}" : "Не удалось создать задачу.";
					}
					if (args.Length == 2 && args[1].Equals("explore", StringComparison.OrdinalIgnoreCase))
					{
						if (CompanionExecutor.StartExplore(out string expMsg))
							CompanionTasks.ParseResourceTask("explore", 0, issuedBy);
						return expMsg;
					}
					string freeText = command.Length > 5 ? command.Substring(5).Trim() : "";
					if (CompanionExecutor.TryHandleNaturalCommand(freeText, issuedBy, out string directMsg))
						return directMsg;
					var custom = CompanionTasks.Enqueue(CompanionTaskType.CustomTask, freeText, issuedBy: issuedBy);
					NativeAgent.Submit(freeText);
					return $"Команда передана ИИ-напарнику: {custom.Summary()}";
				case "rules":
					try
					{
						var patch = System.Text.Json.Nodes.JsonNode.Parse(command.Substring(5).Trim()).AsObject();
						patch["session"] = PvpDuel.Session;
						var result = PvpDuel.UpdateDirective(patch, true);
						return result["error"] != null ? result.ToJsonString()
							: $"Правила обновлены: session={PvpDuel.Session} revision={PvpDuel.Directive.Revision}.";
					}
					catch (Exception ex) { return "Ошибка параметра rules: " + ex.Message; }
				case "stop":
					CompanionExecutor.Stop($"Команда stop от {issuedBy}");
					CompanionFollow.Stop($"Команда stop от {issuedBy}");
					CompanionTasks.CancelAll($"Команда stop от {issuedBy}");
					NativeAgent.Stop();
					PlayerCombat.Stop();
					Combat.Enabled = false;
					Dodge.Enabled = false;
					Combat.Stop();
					Manual.On = true;
					StateSnapshotPlayer.StopRemoteTask();
					ReplaySystem.Stop();
					KeyPress.Clear();
					HttpServerSystem.PendingControl = null;
					return Halt.All();
				case "start":
					Manual.On = false;
					return StartRun.Start(out string why) ? "Полный сценарий запущен." : why;
				case "fight":
					Run("stop", issuedBy);
					Manual.On = false;
					Combat.Enabled = true;
					Dodge.Enabled = true;
					return "Бой и уклонение включены.";
				case "goto":
					if (args.Length != 3 || !int.TryParse(args[1], out int x) || !int.TryParse(args[2], out int y)
						|| x < 1 || y < 1 || x >= Main.maxTilesX - 1 || y >= Main.maxTilesY - 1)
						return "Использование: goto <X-блока> <Y-блока>";
					Run("stop", issuedBy);
					RecedingNav.Start(x, y);
					return $"Перемещение к ({x},{y}).";
				default:
					return "Доступны команды: status, tasks, follow, assist, task, stay, pause, resume, stop, permissions, allow, deny, bind, unbind, start, fight, goto X Y, rules JSON.";
			}
		}
	}

	public class AgentConnectionPlayer : ModPlayer
	{
		public override void PlayerDisconnect() => AgentNetwork.Disconnect(Player.whoAmI);
	}

	public class AiCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "ai";
		public override string Description => "ИИ-напарник: /ai list | /ai <id> follow|assist|task|stay|pause|resume|stop|status|tasks|permissions|allow|deny|bind|unbind|start|fight|goto";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			AiLog.Info(AiLogCategory.Network, $"command mode={Main.netMode} input={input}");
			if (Main.netMode == NetmodeID.SinglePlayer)
			{
				if (args.Length == 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
				{
					caller.Reply($"1:{Main.LocalPlayer?.name ?? "Local"} (одиночная игра, владелец=ты)");
					return;
				}
				if (args.Length >= 2 && int.TryParse(args[0], out _))
				{
					string cmd = string.Join(" ", args, 1, args.Length - 1);
					caller.Reply(AgentNetwork.Run(cmd, Main.LocalPlayer?.name ?? "local"));
					return;
				}
				if (args.Length >= 1)
				{
					string cmd = string.Join(" ", args);
					caller.Reply(AgentNetwork.Run(cmd, Main.LocalPlayer?.name ?? "local"));
					return;
				}
				caller.Reply(Description);
				return;
			}

			if (args.Length == 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
			{
				AgentNetwork.Request(-1, "list");
				return;
			}
			if (args.Length < 2 || !int.TryParse(args[0], out int bot))
			{
				caller.Reply(Description);
				return;
			}
			AgentNetwork.Request(bot, string.Join(" ", args, 1, args.Length - 1));
		}
	}
}
