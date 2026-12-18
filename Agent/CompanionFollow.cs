using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
    public enum FollowState
    {
        Idle,
        Following,
        CatchingUp,
        Blocked,
        HelpingPlayer,
        Waiting,
        Returning
    }

    /// <summary>
    /// Честный контроллер сопровождения игрока (Follow Player) и помощи в бою (Assist Player).
    /// НИКОГДА не телепортирует персонажа: использует обычное движение, прыжки и RecedingNav.
    /// </summary>
    public static class CompanionFollow
    {
        public static bool Enabled { get; private set; }
        public static bool AssistMode { get; private set; }
        public static int TargetPlayerIndex { get; private set; } = -1;
        public static string TargetPlayerName { get; private set; } = "";
        public static FollowState State { get; private set; } = FollowState.Idle;
        public static string LastReason { get; private set; } = "";

        private static float _lastDistancePx;
        private static int _stuckTicks;
        private static int _lastNavTick;
        private static int _lastLogTick;
        private static bool _wasHelpingCombat;

        public static bool StartFollow(string playerName, bool assist, out string message)
        {
            if (Config.I?.FollowPlayerEnabled == false)
            {
                message = "Функция следования отключена в настройках (FollowPlayerEnabled=false).";
                return false;
            }

            int idx = FindActivePlayer(playerName);
            if (idx < 0)
            {
                message = $"Игрок «{playerName}» не найден в сети.";
                return false;
            }

            if (idx == Main.myPlayer && Main.netMode == NetmodeID.MultiplayerClient)
            {
                message = "ИИ не может следовать сам за собой.";
                return false;
            }

            TargetPlayerIndex = idx;
            TargetPlayerName = Main.player[idx].name;
            Enabled = true;
            AssistMode = assist && (Config.I?.AssistPlayerEnabled != false);
            State = FollowState.Following;
            LastReason = AssistMode ? "Сопровождение и помощь" : "Сопровождение";
            _stuckTicks = 0;
            _lastDistancePx = 0f;

            AiLog.Info(AiLogCategory.Follow, $"Старт сопровождения target={TargetPlayerName} (slot={idx}) assist={AssistMode}");
            message = AssistMode
                ? $"Начинаю сопровождать игрока {TargetPlayerName} и помогать ему в бою."
                : $"Начинаю следовать за игроком {TargetPlayerName} (без телепортации).";
            return true;
        }

        public static void Stop(string reason = "Остановлено")
        {
            if (Enabled)
                AiLog.Info(AiLogCategory.Follow, $"Остановка сопровождения: {reason}");
            Enabled = false;
            AssistMode = false;
            TargetPlayerIndex = -1;
            TargetPlayerName = "";
            State = FollowState.Idle;
            LastReason = reason;
            _stuckTicks = 0;
            _wasHelpingCombat = false;
        }

        public static void HandlePlayerDisconnect(int playerIndex)
        {
            if (!Enabled || TargetPlayerIndex != playerIndex) return;
            Stop($"Игрок {TargetPlayerName} вышел из игры");
        }

        public static void Tick(Player self)
        {
            if (!Enabled || self == null || !self.active || self.dead)
                return;

            if (Config.I?.FollowPlayerEnabled == false)
            {
                Stop("FollowPlayerEnabled выключен");
                return;
            }

            // Не перехватываем управление во время ручного режима или приоритетного боя с боссом.
            if (Manual.BlocksAutomation || AutonomousBossAssist.OverridesManualControl)
                return;

            int targetIdx = ResolveTargetIndex();
            if (targetIdx < 0)
            {
                Stop($"Цель «{TargetPlayerName}» недоступна");
                return;
            }

            Player target = Main.player[targetIdx];
            if (target.dead)
            {
                Transition(FollowState.Waiting, "Ожидание возрождения сопровождаемого игрока");
                return;
            }

            // Помощь игроку против ближайших враждебных NPC.
            if (AssistMode && Config.I?.AssistPlayerEnabled != false)
            {
                int threatIdx = FindThreatNear(target, 28f * 16f);
                if (threatIdx >= 0)
                {
                    if (!_wasHelpingCombat)
                    {
                        _wasHelpingCombat = true;
                        Transition(FollowState.HelpingPlayer, $"Защита игрока от {Lang.GetNPCNameValue(Main.npc[threatIdx].type)}");
                        Combat.Enabled = true;
                        AiLog.InfoThrottled(AiLogCategory.Combat, "assist_engage",
                            $"Помощь игроку {target.name}: цель NPC#{threatIdx} ({Lang.GetNPCNameValue(Main.npc[threatIdx].type)})", 3000);
                    }
                    // Поддерживаем движение ближе к цели боя / игроку обычной физикой.
                    DriveToward(self, Main.npc[threatIdx].Center, 4.5f * 16f);
                    return;
                }
                else if (_wasHelpingCombat)
                {
                    _wasHelpingCombat = false;
                    Transition(FollowState.Returning, "Угроза устранена, возвращаюсь к игроку");
                }
            }

            float followDistTiles = Math.Clamp(Config.I?.FollowDistance ?? 6, 2, 24);
            float followDistPx = followDistTiles * 16f;
            float catchUpDistPx = Math.Max(followDistPx * 2.2f, 14f * 16f);

            Vector2 delta = target.Center - self.Center;
            float distPx = delta.Length();

            if (distPx <= followDistPx)
            {
                _stuckTicks = 0;
                Transition(FollowState.Waiting, "Рядом с игроком");
                return;
            }

            if (distPx >= catchUpDistPx)
            {
                Transition(FollowState.CatchingUp, $"Догоняю игрока ({distPx / 16f:F1} кл.)");
                // Используем честный навигатор RecedingNav вместо телепортации.
                if (Main.GameUpdateCount - _lastNavTick >= 120 && !RecedingNav.Active)
                {
                    _lastNavTick = (int)Main.GameUpdateCount;
                    int tx = (int)(target.Center.X / 16f);
                    int ty = (int)(target.Bottom.Y / 16f);
                    if (tx > 1 && ty > 1 && tx < Main.maxTilesX - 1 && ty < Main.maxTilesY - 1)
                    {
                        RecedingNav.Start(tx, ty);
                        AiLog.InfoThrottled(AiLogCategory.Follow, "receding_nav",
                            $"Запущена честная навигация к ({tx},{ty}) для {target.name}", 4000);
                    }
                }
            }
            else
            {
                Transition(FollowState.Following, $"Следую за {target.name} ({distPx / 16f:F1} кл.)");
            }

            // Проверка на застревание по реальному изменению дистанции.
            if (Math.Abs(distPx - _lastDistancePx) < 4f)
            {
                _stuckTicks++;
                if (_stuckTicks > 90)
                {
                    Transition(FollowState.Blocked, "Препятствие на пути к игроку");
                    self.controlJump = true;
                }
            }
            else
            {
                _stuckTicks = 0;
            }
            _lastDistancePx = distPx;

            if (!RecedingNav.Active)
                DriveToward(self, target.Center, followDistPx);
        }

        private static void DriveToward(Player self, Vector2 destination, float stopDistancePx)
        {
            float dx = destination.X - self.Center.X;
            float dy = destination.Y - self.Center.Y;

            if (Math.Abs(dx) > stopDistancePx * 0.6f)
            {
                self.controlLeft = dx < 0f;
                self.controlRight = dx > 0f;
            }

            // Обычный прыжок при препятствии впереди или если цель значительно выше.
            if (dy < -40f || (Math.Abs(self.velocity.X) < 0.25f && (self.controlLeft || self.controlRight)))
                self.controlJump = true;

            if (Main.GameUpdateCount - _lastLogTick >= 180)
            {
                _lastLogTick = (int)Main.GameUpdateCount;
                AiLog.InfoThrottled(AiLogCategory.Follow, "state",
                    $"state={State} target={TargetPlayerName} dx={dx / 16f:F1} dy={dy / 16f:F1}", 3000);
            }
        }

        private static int FindThreatNear(Player target, float radiusPx)
        {
            int best = -1;
            float bestDistSq = radiusPx * radiusPx;
            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (npc == null || !npc.active || npc.friendly || npc.life <= 0 || npc.townNPC || npc.CountsAsACritter)
                    continue;
                if (npc.damage <= 0)
                    continue;
                float dSq = Vector2.DistanceSquared(npc.Center, target.Center);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = i;
                }
            }
            return best;
        }

        private static int ResolveTargetIndex()
        {
            if (TargetPlayerIndex >= 0 && TargetPlayerIndex < Main.maxPlayers)
            {
                Player p = Main.player[TargetPlayerIndex];
                if (p != null && p.active && (string.IsNullOrEmpty(TargetPlayerName) || string.Equals(p.name, TargetPlayerName, StringComparison.OrdinalIgnoreCase)))
                    return TargetPlayerIndex;
            }
            return FindActivePlayer(TargetPlayerName);
        }

        private static int FindActivePlayer(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            string clean = name.Trim();
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active && string.Equals(p.name, clean, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private static void Transition(FollowState next, string reason)
        {
            if (State == next && LastReason == reason) return;
            State = next;
            LastReason = reason;
            AiLog.InfoThrottled(AiLogCategory.Follow, $"transition_{next}", $"Состояние: {next} — {reason}", 2000);
        }

        public static string StatusText()
        {
            if (!Enabled) return "следование=выкл";
            return $"следование={State} цель={TargetPlayerName} помощь={(AssistMode ? "вкл" : "выкл")} ({LastReason})";
        }
    }
}
