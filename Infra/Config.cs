
using System.Collections.Generic;
using System.ComponentModel;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace TerraBlind
{
    // Одна запись на каждого босса. Автоматически заполняется при запуске.
    // Текст по умолчанию берётся из кода.
    public class BossOverride
    {
        // Какой босс. Заполняется автоматически.
        // Если изменить значение неправильно, запись перестанет работать.
        [DefaultValue("")]
        public string Boss = "";

        [DefaultValue(true)]
        public bool Enabled = true;

        [System.ComponentModel.DataAnnotations.StringLength(4000)]
        [DefaultValue("")]
        public string HowItFights = "";

        public override string ToString()
            => (string.IsNullOrWhiteSpace(Boss) ? "?" : Boss) + (Enabled ? "" : " [выкл.]");
    }

    // Все действия выполняются локально:
    // отображение интерфейса, наложение баффов и изменение местности под игроком.
    // Поэтому используется ClientSide.
    public class Config : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ClientSide;

        public static Config I => ModContent.GetInstance<Config>();

        [DefaultValue(false)]
        public bool AiClient;

        [Header("ИИ-агент")]
        [DefaultValue(true)]
        public bool AgentEnabled = true;

        // Автоматически вступать в бой с обнаруженным PvE-боссом.
        // Если базовый контроллер не справляется, подключать основной ИИ.
        [DefaultValue(true)]
        public bool AutoBossAssist = true;

        [DefaultValue(false)]
        public bool AgentUseCodex = false;

        [DefaultValue("")]
        public string AgentCodexPath = "";

        [DefaultValue("gpt-6-luna")]
        public string AgentCodexModel = "gpt-6-luna";

        [DefaultValue("")]
        public string AgentApiKey = "";

        [DefaultValue("http://127.0.0.1:11434/v1")]
        public string AgentBaseUrl = "http://127.0.0.1:11434/v1";

        [DefaultValue("qwen2.5:3b")]
        public string AgentModel = "qwen2.5:3b";

        [DefaultValue("Ты ИИ-напарник в Terraria. Общайся на русском языке. Твоя главная задача — реально управлять персонажем через доступные игровые инструменты, а не просто описывать действия. Получай состояние игрового мира, анализируй инвентарь, самостоятельно выбирай инструменты, выполняй действия и проверяй результат. Если задача состоит из нескольких этапов, последовательно выполняй их. Не утверждай, что выполнил действие, если оно не было выполнено.")]
        public string AgentPersona = "Ты ИИ-напарник в Terraria. Общайся на русском языке. Твоя главная задача — реально управлять персонажем через доступные игровые инструменты, а не просто описывать действия. Получай состояние игрового мира, анализируй инвентарь, самостоятельно выбирай инструменты, выполняй действия и проверяй результат. Если задача состоит из нескольких этапов, последовательно выполняй их. Не утверждай, что выполнил действие, если оно не было выполнено.";

        [DefaultValue("Русский")]
        public string AgentLanguage = "Русский";

        [Header("AutonomousCompanion")]
        [DefaultValue(true)]
        public bool EnableAutonomousAI = true;

        [DefaultValue(true)]
        public bool EnableContinuousDecisionLoop = true;

        [Range(500, 30000)]
        [DefaultValue(1500)]
        public int DecisionIntervalMs = 1500;

        [DefaultValue(false)]
        public bool AllowOtherPlayersControl = false;

        [DefaultValue(true)]
        public bool FollowPlayerEnabled = true;

        [DefaultValue(true)]
        public bool AssistPlayerEnabled = true;

        [Range(2, 24)]
        [DefaultValue(6)]
        public int FollowDistance = 6;

        [DefaultValue(true)]
        public bool TaskQueueEnabled = true;

        [DefaultValue(true)]
        public bool TaskRecoveryEnabled = true;

        [DefaultValue("http://127.0.0.1:11434")]
        public string OllamaEndpoint = "http://127.0.0.1:11434";

        [DefaultValue("qwen2.5:3b")]
        public string OllamaModel = "qwen2.5:3b";

        [Range(10, 300)]
        [DefaultValue(120)]
        public int RequestTimeout = 120;

        [Range(0, 5)]
        [DefaultValue(2)]
        public int MaxRetries = 2;


        [Header("Помощь")]
        [DefaultValue(false)]
        public bool AlwaysGillsAndShine;

        // Fair-play mode disables project-side concessions that grant resources,
        // equipment, extra reach, or accelerated mining instead of normal gameplay.
        [DefaultValue(true)]
        public bool EnableFairPlay = true;

        // Kept for backwards-compatible config deserialization. Ignored in fair-play mode.
        [DefaultValue(false)]
        public bool FastMining = false;


        [Header("Навигация")]
        // По умолчанию отключено.
        // Изменяет алгоритм выбора стороны движения,
        // который долго оптимизировался.
        [DefaultValue(false)]
        public bool AvoidDanger;

        // По умолчанию отключено.
        // Агент самостоятельно атакует оружием.
        // Может конфликтовать с размещением блоков и добычей.
        [DefaultValue(false)]
        public bool FightBack;

        // По умолчанию отключено.
        // Во время битвы с боссом агент самостоятельно уклоняется
        // от атак и рывков босса. Может конфликтовать с Move/Jump
        // и системой поиска пути.
        [DefaultValue(false)]
        public bool DodgeBoss;

        [DefaultValue(true)]
        public bool AimAhead = true;

        // Режим сравнения: намерения движения выбираются случайно
        // каждые 300 мс без обращения к Jev.
        // Используется для оценки эффективности Jev.
        [DefaultValue(false)]
        public bool RandomBrain;

        // Если отключено, Jev не получает знания о боссах.
        // Остаются только информация об арене и общие параметры.
        // Используется для проверки эффективности базы знаний.
        [DefaultValue(true)]
        public bool BossKnowledge;

        // Редактирование тактики боссов в игре.
        // Отдельная страница, поскольку описание тактики
        // представляет собой большой текст.
        [SeparatePage]
        public List<BossOverride> BossPlaybook = new();

        // Если оставить пустым, ключ будет искаться
        // в переменных окружения и ~/.typesafe_key.
        // Если указать ключ здесь, он будет сохранён
        // в ModConfigs/TerraBlind.json.
        [DefaultValue("")]
        public string TypeSafeKey;


        [Header("Отладка")]
        [DefaultValue(true)]
        public bool ShowOverlay;

        // Отдельный переключатель.
        // Позволяет видеть мысли Jev без включения
        // всей сетки визуализации.
        [DefaultValue(false)]
        public bool ShowJevHud;

        // Траектории A* и исследуемые точки.
        // Они создают наиболее плотную визуализацию
        // и могут перекрывать игровую информацию.
        [DefaultValue(false)]
        public bool ShowPlannerTrails;


        public override void OnChanged()
        {
            PathVisSystem.Enabled = ShowOverlay;
            PathVisSystem.ShowPlanner = ShowPlannerTrails;

            RiskLayer.Enabled = AvoidDanger;

            Combat.Enabled = FightBack;
            Combat.UseLead = AimAhead;

            Dodge.Enabled = DodgeBoss;

            if (Dodge.RandomBrain != RandomBrain)
                DiagLog.Write($"[уклонение] Мозг переключён на {(RandomBrain ? "случайный" : "Jev")}");

            Dodge.RandomBrain = RandomBrain;

            BossBook.UseKnowledge = BossKnowledge;

            // Здесь также необходимо заполнить список.
            // OnChanged вызывается повторно после PostSetupContent,
            // но список экземпляров к этому моменту может быть пустым.
            // Без повторного заполнения уже добавленные записи
            // могут быть сброшены до нуля.
            BossBook.Seed(BossPlaybook);
            BossBook.SetOverrides(BossPlaybook);

            if (EnableFairPlay && FastMining)
            {
                FastMining = false;
                AiLog.Info(AiLogCategory.FairPlay, "FastMining принудительно отключён, так как EnableFairPlay=true.");
            }
            if (!string.IsNullOrWhiteSpace(OllamaEndpoint) && !OllamaEndpoint.Contains("/v1"))
                AgentBaseUrl = OllamaEndpoint.TrimEnd('/') + "/v1";
            if (!string.IsNullOrWhiteSpace(OllamaModel))
                AgentModel = OllamaModel.Trim();

            JevHud.Enabled = ShowJevHud;
        }
    }


    // Заполнять список необходимо после PostSetupContent.
    // ContentSamples.Initialize выполняется после SetupContent
    // (ModContent.cs:513).
    // ModConfig.OnLoaded вызывается до Mod.Load,
    // поэтому список боссов в этот момент ещё пуст.
    public class BossPlaybookSeeder : Terraria.ModLoader.ModSystem
    {
        public override void PostSetupContent()
        {
            var c = Config.I;

            if (c == null)
            {
                DiagLog.Write("[база боссов] Config.I пустой во время PostSetupContent. Заполнение не выполнено.");
                return;
            }

            int before = c.BossPlaybook.Count;

            BossBook.Seed(c.BossPlaybook);

            DiagLog.Write(
                $"[база боссов] Добавлено записей: {c.BossPlaybook.Count - before}. Всего записей: {c.BossPlaybook.Count}"
            );

            BossBook.SetOverrides(c.BossPlaybook);
        }
    }
}
