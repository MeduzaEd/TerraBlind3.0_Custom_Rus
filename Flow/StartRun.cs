using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
	// 【/tb 1 的全流程,搬进 mod】。原来这一整套编排在 python 的 _run_from_zero 里,
	// 而它每一步都要 HTTP 往返 --- 发布时想把 python 切掉就得连流程一起丢。
	//
	// 相位链:收火把 → 选址 → 走过去 → 盖房 → 下地狱 → 地狱全套。
	// 【不砍树】:木头 9999 常驻,那一段没意义了
	// 失败即停,原因写进 Reason,和 python 的 say(...) + return 一个意思。
	public static class StartRun
	{
		public enum Ph { Idle, Torch, Site, GotoSite, House, Descend, Hell, Done }

		public static Ph Phase = Ph.Idle;
		public static bool IsRunning => Phase != Ph.Idle && Phase != Ph.Done;
		public static string Outcome = "idle";
		public static string Reason = "";

		// 和 python 那份保持一致 (RUN1_BUILD_WOOD / RUN1_ROAD_WOOD / RUN1_NEED)
		const int NeedTorch = 4;
		const int HouseW = 21, HouseH = 10;
		const int NeedPlatforms = 20;   // 开工前手上至少要有这么多平台
		const int SkipNearCells = 60;
		const int StopTimeout = 60 * 240;   // 单站走多久还没办成就放弃(python 的 NAV_TIMEOUT_S)   // 这么近的宝藏不判"在身后",直接去拿

		static int _frames;
		static int _siteX, _siteY;
		static bool _haveTarget;
		static List<(int x, int y, string kind)> _route = new();
		static int _routeIdx;

		public static bool Start(out string why)
		{
			why = "";
			var denied = AgentTools.ControlSession.CheckWorkflow("start_run");
			if (denied != null) { why = denied["error"].ToString(); return false; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return false; }
			if (IsRunning) { why = "Процесс уже выполняется."; return false; }
			_route.Clear(); _routeIdx = 0; _haveTarget = false; _routeReady = null; _sideTrip = false; _sideHeart = null; _stop = null; _crystalStall = 0; _crystalSwung = false; _atHellEnd = false; _hellEndTries = 0; _siteTries = 0;
			GreedPickup.Reset();
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[старт] Начало: игрок ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}), древесина={Have(ItemID.Wood)}, факелы={Have(ItemID.Torch)}.");
			Chatter.Say("[TerraBlind] Начинаю: собрать факелы → построить дом → спуститься в Ад.", 120, 255, 120);
			Go(Ph.Torch);
			return true;
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			RecedingNav.Stop(); TreasureGrab.Stop(); HouseBuilder.Stop();
			Phase = Ph.Idle;
			DiagLog.Write("[старт] Остановлено.");
		}

		static void Fail(string r)
		{
			Outcome = "stuck"; Reason = r; Phase = Ph.Idle;
			DiagLog.Write($"[start] STUCK {r}");
			Chatter.Say($"[TerraBlind] {r}", 255, 120, 120);
		}

		static void Go(Ph next)
		{
			Phase = next; _frames = 0; _haveTarget = false;
			DiagLog.Write($"[start] → {next}");
		}

		static int Have(int id) => Predicates.Have(id);

		public static void Tick()
		{
			if (!IsRunning) return;
			if (AgentTools.ControlSession.CheckWorkflow("start_run") != null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Fail("no_player"); return; }
			_frames++;

			switch (Phase)
			{
				// 火把合不出来(要凝胶,这世界不刷怪),只能开箱;顺着下丛林的路收,够了就停
				case Ph.Torch:
				{
					if (Have(ItemID.Torch) >= NeedTorch)
					{ DiagLog.Write($"[старт] Факелов достаточно ({Have(ItemID.Torch)}/{NeedTorch})."); Go(Ph.Site); return; }
					if (_frames > 60 * 900) { Fail($"Истекло время сбора факелов: собрано {Have(ItemID.Torch)}/{NeedTorch}."); return; }
					// 到了再开箱,和下降那段同一个分工,同样要排在最前面
					if (_stop.HasValue && Main.GameUpdateCount - _stopAt > StopTimeout)
					{
						var sv2 = _stop.Value;
						DiagLog.Write($"[старт] Цель ({sv2.x},{sv2.y}) не достигнута вовремя; пропускаю.");
						GreedPickup.MarkDone(sv2.x, sv2.y);
						RecedingNav.Stop(); TreasureGrab.Stop();
						_stop = null; _sideTrip = false; _sideHeart = null;
						return;
					}
					if (_stop.HasValue && !_sideTrip && !RecedingNav.Active && !TreasureGrab.IsRunning)
					{
						var st2 = _stop.Value; _stop = null;
						DiagLog.Write($"[старт] Достигнута точка ({st2.x},{st2.y}); навигация={RecedingNav.LastStop}, блок на месте={Main.tile[st2.x, st2.y].HasTile}.");
						if (Main.tile[st2.x, st2.y].HasTile
							&& !TreasureGrab.Start(st2.x, st2.y, out string tw2))
							DiagLog.Write($"[старт] Не удалось открыть цель ({st2.x},{st2.y}): {tw2}");
						return;
					}
					if (!TreasureGrab.IsRunning && GreedSideTrip()) return;
					if (RecedingNav.Active || TreasureGrab.IsRunning) return;
					if (_route.Count == 0)
					{
						if (_routeBusy) return;                    // 后台在算,等着
						if (_routeReady == null) { RequestRoute(); return; }
						_route = _routeReady; _routeReady = null; _routeIdx = 0;
						if (_route.Count == 0) { Fail("没找到下地狱的主道,收不了火把"); return; }
						DiagLog.Write($"[старт] На маршруте найдено точек с сокровищами: {_route.Count}.");
					}
					// 走完了还不够:没光 NPC 不住,盖了也白盖
					if (_routeIdx >= _route.Count)
					{ Fail($"路上的箱子开完了,火把只有{Have(ItemID.Torch)}/{NeedTorch},没光 NPC 不住"); return; }
					var stop = _route[_routeIdx++];
					if (stop.kind == "heart") return;         // 生命水晶不挖
					if (GreedPickup.Looted(stop.x, stop.y))
					{ DiagLog.Write($"[старт] Пропускаю ({stop.x},{stop.y}): предметы здесь уже собраны."); return; }
					if (!Main.tile[stop.x, stop.y].HasTile)
					{ DiagLog.Write($"[старт] Пропускаю ({stop.x},{stop.y}): клетка уже пуста."); return; }
					DiagLog.Write($"[старт] Открываю сундук [{_routeIdx}/{_route.Count}] ({stop.x},{stop.y}); факелы={Have(ItemID.Torch)}/{NeedTorch}.");
					GreedPickup.MarkDone(stop.x, stop.y);   // 主链要去的,顺路那层别再算一遍
					_stop = stop; _stopAt = Main.GameUpdateCount;
					RecedingNav.Start(stop.x, stop.y, RecedingNav.Mode.Reach);
					return;
				}

				// 房子就是一个 21x10 的矩形,at 是左下角。选址只问一件事:这个框里空不空
				case Ph.Site:
				{
					if (!Predicates.ScanHouse(ActExecutor.OriginCx(p), ActExecutor.OriginCy(p),
							HouseW, HouseH, 200, out _siteX, out _siteY, out int scanned))
					{ Fail($"Рядом нет свободного места для дома {HouseW}x{HouseH} (проверено клеток: {scanned})."); return; }
					DiagLog.Write($"[старт] Нижний левый угол дома: ({_siteX},{_siteY}).");
					Chatter.Say($"[TerraBlind] Место дома: ({_siteX},{_siteY}), направляюсь туда.", 120, 255, 120);
					Go(Ph.GotoSite);
					return;
				}

				// 走到房址那一带就行,精准踩上左下角是 HouseBuilder 的 Ph.Lift 干的
				case Ph.GotoSite:
				{
					if (RecedingNav.Active) return;
					if (_frames > 60 * 300) { Fail($"Не удалось добраться до места дома ({_siteX},{_siteY})."); return; }
					// 自己验位置:nav 会在半路停下还报 done(python 那边同样不信它,差 6 列就重走)
					int gap = System.Math.Abs(ActExecutor.OriginCx(p) - _siteX);
					if (!_haveTarget || gap > 6)
					{
						if (_haveTarget && ++_siteTries > 3)
						{ Fail($"Не удалось добраться до рабочей позиции по X={_siteX}; осталось {gap} клеток."); return; }
						_haveTarget = true;
						DiagLog.Write($"[старт] Направляюсь к дому X={_siteX}; игрок ({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}), осталось {gap} клеток, попытка {_siteTries}.");
						RecedingNav.Start(_siteX, HouseBuilder.LadderFootRow(_siteX, _siteY));
						return;
					}
					// 没平台开工必死:pillar 垫不上去,当场判"爬不动"
					if (Have(PlatformStock.ItemId) < NeedPlatforms)
					{
						if (_frames % 120 == 1)
							DiagLog.Write($"[старт] Ожидаю платформы: {Have(PlatformStock.ItemId)}/{NeedPlatforms}.");
						return;
					}
					// 【盖房前先把下一段的场建起来】。建场是秒级的,而盖房要几十秒 ---
					// 让它在这期间后台跑完,房子一好人直接动身
					HttpServerSystem.WarmDescentAsync("jungle");
					if (!HouseBuilder.Start(4, 1, _siteX, _siteY, out string hw))
					{ Fail($"开不了工:{hw}"); return; }
					Chatter.Say("[TerraBlind] Начинаю строить дом.", 120, 255, 120);
					Go(Ph.House);
					return;
				}

				case Ph.House:
				{
					if (HouseBuilder.IsRunning) return;
					if (HouseBuilder.Outcome != "done")
					{ Fail($"Не удалось построить дом: {HouseBuilder.Outcome}/{HouseBuilder.Reason}."); return; }
					// python 那份在下地狱前也补一次平台(_top_up_platforms) --- 平台是寻路的耗材
					if (Have(PlatformStock.ItemId) < NeedPlatforms)
					{
						if (_frames % 120 == 1)
							DiagLog.Write($"[старт] Перед спуском в Ад ожидаю платформы: {Have(PlatformStock.ItemId)}/{NeedPlatforms}.");
						return;
					}
					DiagLog.Write("[старт] Дом построен.");
					Chatter.Say("[TerraBlind] Дом готов, спускаюсь в Ад.", 120, 255, 120);
					Go(Ph.Descend);
					return;
				}

				// 下地狱。走 itinerary 链,逐站导航 + 顺手收
				case Ph.Descend:
				{
					// 【排最前面】:顺路采集和"取下一站"抢先执行的话 _stop 就被覆盖了
					if (_stop.HasValue && _frames % 300 == 1)
						DiagLog.Write($"[старт] Ожидаю обработки цели ({_stop.Value.x},{_stop.Value.y}), тип={_stop.Value.kind}, навигация={RecedingNav.Active}, сбор={TreasureGrab.IsRunning}, обходной заход={_sideTrip}.");
					// 单站超时:走不到就放弃这一站接着走,别让 A* 每 300 帧白算一次(python 那边是 NAV_TIMEOUT_S)
					if (_stop.HasValue && Main.GameUpdateCount - _stopAt > StopTimeout)
					{
						var sv = _stop.Value;
						DiagLog.Write($"[старт] Цель ({sv.x},{sv.y}) не обработана за {StopTimeout} кадров; пропускаю. Игрок=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}).");
						GreedPickup.MarkDone(sv.x, sv.y);
						RecedingNav.Stop(); TreasureGrab.Stop();
						_stop = null; _sideTrip = false; _sideHeart = null;
						return;
					}
					if (_stop.HasValue && !_sideTrip && !RecedingNav.Active && !TreasureGrab.IsRunning)
					{
						var st = _stop.Value;
						if (!Main.tile[st.x, st.y].HasTile)
						{ _stop = null; DiagLog.Write($"[старт] Цель ({st.x},{st.y}) больше не существует."); return; }
						// 【水晶要挖,不是开箱】。它占 2x2,四格都挖掉才从地图上消失 ---
						// 留在 _stop 里一帧挖一格,挖没了上面那道 HasTile 自然放行
						if (st.kind == "heart") { MineCrystal(p, st.x, st.y); return; }
						_stop = null;
						DiagLog.Write($"[старт] Достигнута цель ({st.x},{st.y}); игрок=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}), навигация={RecedingNav.LastStop}.");
						if (!TreasureGrab.Start(st.x, st.y, out string sw))
							DiagLog.Write($"[старт] Не удалось обработать цель ({st.x},{st.y}): {sw}");
						return;
					}
					// nav 跑着也要扫:等它跑完人早过去了,这是漏宝的主因
					if (!TreasureGrab.IsRunning && GreedSideTrip()) return;
					if (RecedingNav.Active || TreasureGrab.IsRunning) return;
					if (_frames > 60 * 60 * 30) { Fail("Истекло время спуска в Ад."); return; }
					if (!_haveTarget)
					{
						// 盖房前预热过一趟,这里多半直接就有了
						if (_routeBusy) return;
						if (_routeReady == null) { RequestRoute(); return; }
						_route = _routeReady; _routeReady = null; _routeIdx = 0; _haveTarget = true;
						if (_route.Count == 0) { Fail("Не удалось рассчитать маршрут в Ад."); return; }
						DiagLog.Write($"[старт] Маршрут спуска содержит остановок: {_route.Count}.");
						return;
					}
					if (_routeIdx < _route.Count)
					{
						var stop = _route[_routeIdx++];
						int pcx = ActExecutor.OriginCx(p), pcy = ActExecutor.OriginCy(p);
						int d = System.Math.Abs(pcx - stop.x) + System.Math.Abs(pcy - stop.y);
						int ph2 = HttpServerSystem.DescentH(pcx, pcy), th = HttpServerSystem.DescentH(stop.x, stop.y);
						// 【在身后 = 去那儿得往上爬】。原来 +30 只是 10 格横走的价:拐去 1063 之后,线上同一
						// 深度的 (1151,662) H 只高 69 就被判成身后。H 涨得比平着走过去还多才是上游
						if (d > SkipNearCells && ph2 >= 0 && th >= 0 && th - ph2 > MazeWand.FlatTripH(d))
						{ DiagLog.Write($"[старт] Пропускаю точку [{_routeIdx}/{_route.Count}] ({stop.x},{stop.y}): подъём по H={th} относительно игрока H={ph2} дороже горизонтального пути на {d} клеток; точка осталась позади."); return; }
						// 顺路已经捡掉的东西计划里还留着,轮到它时人会跑回去捡空气。
						// 掏空的箱子不消失,HasTile 判不出来,只能靠记账那一份
						if (GreedPickup.Looted(stop.x, stop.y))
						{ DiagLog.Write($"[старт] Пропускаю [{_routeIdx}/{_route.Count}] ({stop.x},{stop.y}): предметы уже собраны."); return; }
						if (!Main.tile[stop.x, stop.y].HasTile)
						{ DiagLog.Write($"[старт] Пропускаю [{_routeIdx}/{_route.Count}] ({stop.x},{stop.y}): клетка пуста."); return; }
						DiagLog.Write($"[старт] Спуск [{_routeIdx}/{_route.Count}]: тип={stop.kind}, позиция=({stop.x},{stop.y}), дистанция={d}, H цели={th}, H игрока={ph2}.");
						GreedPickup.MarkDone(stop.x, stop.y);   // 主链要去的,顺路那层别再算一遍
						// 走路归寻路:TreasureGrab 的 MaxGoto 只有 30 秒,跑长途必超时判死
						_stop = stop; _stopAt = Main.GameUpdateCount;
						// 水晶要走到跟前才挖得着。Snap 会吸到旁边能站的格 --- Stand 会去站水晶本身那个实心格,永远到不了
						RecedingNav.Start(stop.x, stop.y,
							stop.kind == "heart" ? RecedingNav.Mode.Snap : RecedingNav.Mode.Reach);
						return;
					}
					// 链走完了不等于到地狱:人停在最后一站宝藏那儿,离 A 点还差一百多行
					if (!_atHellEnd)
					{
						// 用 HellLanding 不是 DescentEnd:后者是线上一格,可能是实心,站不进去
						var (ax, ay) = StateSnapshotPlayer.HellLanding();
						if (ax <= 0) { Fail("Не удалось найти место для приземления в Аду."); return; }
						int mycx = ActExecutor.OriginCx(p), mycy = ActExecutor.OriginCy(p);
						// 判据就是寻路自己说 done,不另编一套坐标校验(python 那份也只看 nav 的结论)
						if (_hellEndTries > 0 && RecedingNav.LastStop == "done")
						{ _atHellEnd = true; DiagLog.Write($"[старт] Достигнута точка A ({ax},{ay}); игрок=({mycx},{mycy})."); return; }
						if (++_hellEndTries > 3)
						{ Fail($"走不到 A 点({ax},{ay}),人({mycx},{mycy}) 最后一次nav={RecedingNav.LastStop}"); return; }
						DiagLog.Write($"[старт] Маршрут пройден; направляюсь к точке A ({ax},{ay}), игрок=({mycx},{mycy}), попытка={_hellEndTries}, предыдущий результат={RecedingNav.LastStop}.");
						// Snap:目标是线上一格,它会吸到旁边能站的格。Stand 会在末段每帧同步跑 A*,地狱地形一帧卡死游戏
						RecedingNav.Start(ax, ay, RecedingNav.Mode.Snap);
						return;
					}
					// 到地狱了,交给地狱那一套
					if (!StateSnapshotPlayer.StartHellRun(out string hrw))
					{
						// "还在空中"是让你等落地再试,不是失败(/hell_run 端点也是重新排队)
						if (hrw.Contains("还在空中"))
						{
							if (_frames % 120 == 1) DiagLog.Write($"[start] {hrw}");
							return;
						}
						Fail($"地狱流程起不来:{hrw}"); return;
					}
					Chatter.Say("[TerraBlind] Достигнут Ад.", 120, 255, 120);
					Go(Ph.Hell);
					return;
				}

				// 地狱那一整套编排在 StartHellRun 里,这儿只等它跑完
				case Ph.Hell:
				{
					if (StateSnapshotPlayer.HellRunPhase() != "idle") return;
					Outcome = "done"; Phase = Ph.Done;
					DiagLog.Write("[старт] Весь процесс завершён.");
					Chatter.Say("[TerraBlind] Весь процесс завершён.", 120, 255, 120);
					return;
				}
			}
		}

		// 【必须后台跑】。RouteJsonFor 里是全图 Dijkstra + 每个宝藏一次建场,约 4 秒 ---
		// 放主线程 Tick 里就是整局卡死 4 秒。算好了写 _route,Tick 每帧看它有没有到
		static bool _routeBusy;
		static List<(int x, int y, string kind)> _routeReady;
		static void RequestRoute()
		{
			if (_routeBusy) return;
			_routeBusy = true; _routeReady = null;
			DiagLog.Write("[старт] Начат фоновый расчёт маршрута.");
			System.Threading.Tasks.Task.Run(() =>
			{
				try
				{
					var one = ParseRoute(HttpServerSystem.RouteJsonFor("jungle", "{}"));
					// 木箱少于 2 个就放宽挖掘额度重查一次,多出来才换(python 的 _tally 那段)
					int wood = one.FindAll(t => t.kind == "wood_chest").Count;
					if (wood < 2)
					{
						var two = ParseRoute(HttpServerSystem.RouteJsonFor("jungle", "{\"dig_max\":30,\"dig_max2\":40}"));
						int wood2 = two.FindAll(t => t.kind == "wood_chest").Count;
						DiagLog.Write($"[старт] Найдено деревянных сундуков: {wood}; после расширения радиуса копания до 30 клеток: {wood2}.");
						if (wood2 > wood) one = two;
					}
					_routeReady = one;
				}
				catch (System.Exception e) { DiagLog.Write($"[старт] Ошибка расчёта маршрута: {e.Message}"); _routeReady = new List<(int, int, string)>(); }
				finally { _routeBusy = false; }
			});
		}

		// 从那份 JSON 里取 itinerary。【绝不在这儿重算】---
		// 选址/算线只有 mod 那一份,再推一遍就是第二套判据
		static List<(int x, int y, string kind)> ParseRoute(string json)
		{
			var outp = new List<(int x, int y, string kind)>();
			int at = json.IndexOf("\"itinerary\":[");
			if (at < 0) return outp;
			var rx = new System.Text.RegularExpressions.Regex(
				"\\{\"x\":(\\d+),\"y\":(\\d+),\"kind\":\"([a-z_]+)\"");
			foreach (System.Text.RegularExpressions.Match m in rx.Matches(json.Substring(at)))
				outp.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Value));
			return outp;
		}

		// 身边有值得捡的就拐一趟。返回 true = 这一帧归顺路采集管,主链先让开。
		// 【捡完自己回来】:TreasureGrab 跑完,主链下一帧照旧从人当前位置继续
		static bool _atHellEnd;      // 走到 A 点(下降线终点)了没 --- tb 2 是直接传到这儿的
		static int _hellEndTries;
		static (int x, int y, string kind)? _stop;   // 正在赶去的那一站,到了再开箱
		static uint _stopAt;                        // 这一站是什么时候起的,用来判超时
		static int _siteTries;                      // 去房址重走了几次
		static bool _sideTrip;
		static (int x, int y)? _sideHeart;   // 顺路那颗水晶,要一帧挖一格
		// 照 python:发一次 use_item,协调器自己挥到"地图上没了"为止,不是一格一格挖
		static int _crystalStall;
		const int CrystalStallMax = 60 * 60;
		static void MineCrystal(Player p, int x, int y)
		{
			if (p == null) return;
			if (ItemUseCoordinator.IsActive) return;          // 正在挥,等它
			if (!Main.tile[x, y].HasTile)
			{ CrystalDone(x, y, "挖掉了"); return; }
			// 上一趟的结论:够不着/啃不动/被挡,拉黑走人 --- 别被怪推开后来回空跑
			string r = ItemUseCoordinator.Reason;
			if (_crystalSwung && (r == "out_of_reach" || r == "tool_weak" || r == "blocked"))
			{ DiagLog.Write($"[старт] Кристалл жизни ({x},{y}) исключён из маршрута: {r}."); CrystalDone(x, y, $"пропущен ({r})"); return; }
			if (++_crystalStall > CrystalStallMax)
			{ CrystalDone(x, y, $"挖不动超时,人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})"); return; }
			int pk = ClearWay.PickSlot(p);
			if (pk < 0) { CrystalDone(x, y, "没镐"); return; }
			_crystalSwung = true;
			ItemUseCoordinator.Start(new ItemUseRequest
			{ TargetWx = x, TargetWy = y, Slot = pk, DurationTicks = 0, Strict = true });
			DiagLog.Write($"[старт] Добываю кристалл жизни ({x},{y}); игрок=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}).");
		}

		static bool _crystalSwung;
		static void CrystalDone(int x, int y, string note)
		{
			DiagLog.Write($"[старт] Кристалл жизни ({x},{y}): {note}.");
			GreedPickup.MarkDone(x, y);
			_crystalStall = 0; _crystalSwung = false;
			_stop = null; _sideHeart = null; _sideTrip = false;
		}

		static bool GreedSideTrip()
		{
			if (_sideTrip)
			{
				// 顺路那颗水晶:寻路到了就一帧挖一格,挖没了才算完
				if (_sideHeart.HasValue)
				{
					if (RecedingNav.Active) return true;
					var h = _sideHeart.Value;
					if (Main.tile[h.x, h.y].HasTile) { MineCrystal(Main.LocalPlayer, h.x, h.y); return true; }
					// 水晶挖没了 = 拿到了(MineCrystal 里已经记过账)。这一趟没经过 TreasureGrab,
					// 别去读它的 Outcome --- 那是上一个箱子留下的
					_sideHeart = null; _sideTrip = false;
					DiagLog.Write("[подбор] Попутный кристалл жизни добыт.");
				}
				else
				{
				_sideTrip = false;
				// 【拿到了才记账】。选中就拉黑的话,这一趟失败就再也不回来了
				if (TreasureGrab.Outcome == "done" || TreasureGrab.Outcome == "partial")
					GreedPickup.MarkDone(TreasureGrab.At.x, TreasureGrab.At.y);
				DiagLog.Write($"[попутный-сбор] Обходная цель завершена: {TreasureGrab.Outcome}/{TreasureGrab.Reason}.");
				}
				// 【捡完回原路】。打断时把原目标记在 _stop 里,这儿重新起一趟 ---
				// 不重发的话人就停在岔路上,主链以为"到了"直接取下一站
				if (_stop.HasValue)
				{
					var b = _stop.Value;
					DiagLog.Write($"[попутный-сбор] Возвращаюсь на основной маршрут к ({b.x},{b.y}), тип={b.kind}.");
					// 和主链派站同一把尺子:水晶要走到跟前才挖得着,Reach 会停在够不着的地方
					RecedingNav.Start(b.x, b.y,
						b.kind == "heart" ? RecedingNav.Mode.Snap : RecedingNav.Mode.Reach);
					return true;
				}
				return false;
			}
			var hit = GreedPickup.Poll();
			if (hit == null) return false;
			var (gx, gy, isHeart) = hit.Value;
			// 【边走边拐】。python 那份是 nav_to 全程带 greed,随时打断去捡 ---
			// 只在主链空档扫的话,一趟长途下来路过的箱子全漏了
			RecedingNav.Stop();
			if (isHeart)
			{
				// 和主链那条同一把尺子:Snap 吸到旁边能站的格
				_sideHeart = (gx, gy);
				_sideTrip = true;
				RecedingNav.Start(gx, gy, RecedingNav.Mode.Snap);
				return true;
			}
			if (!TreasureGrab.Start(gx, gy, out string gw))
			{ DiagLog.Write($"[попутный-сбор] Не удалось обработать цель ({gx},{gy}): {gw}"); return false; }
			_sideTrip = true;
			return true;
		}

		public static string StatusJson()
			=> $"{{\"running\":{(IsRunning ? "true" : "false")},\"phase\":\"{Phase}\",\"outcome\":\"{Outcome}\",\"reason\":\"{HttpServerSystem.JsonEscPublic(Reason)}\"}}";
	}
}
