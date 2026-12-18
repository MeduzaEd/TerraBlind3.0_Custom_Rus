using Terraria;

namespace TerraBlind
{
    // Переключение между ручным и автоматическим управлением.
    // Во время автономной встречи с PvE-боссом управление принадлежит ботовому контроллеру;
    // повторное нажатие клавиши вручную приостанавливает его до ухода босса.
    public static class Manual
    {
        public static bool On;

        // Флаг ручного режима не блокирует ботовый PvE-контур, пока тот явно активен.
        public static bool BlocksAutomation => On && !AutonomousBossAssist.OverridesManualControl;

        public static void Toggle()
        {
            if (AutonomousBossAssist.EncounterActive)
            {
                if (!AutonomousBossAssist.ManualTakeover)
                {
                    On = true;
                    AutonomousBossAssist.SuppressUntilEncounterEnds();
                }
                else
                {
                    On = false;
                    AutonomousBossAssist.ResumeAfterManualTakeover();
                }
            }
            else
            {
                On = !On;
                if (!On) AgentTools.ResumePausedActionsAfterBoss();
            }

            Main.NewText(On ? "[TerraBlind] ручное управление" : "[TerraBlind] автоматическое управление", 255, 220, 120);
            DiagLog.Write($"[manual] {(On ? "передача управления игроку" : "возврат автоматического управления")}");
        }
    }
}
