using Terraria.ModLoader;

namespace TerraBlind
{
	// /vis on|off, 调试图层的总включенывыключены。включенывыключены本身在模组配置里,这条命令只是游戏内的快捷方式:
	// 录像时要临时выключены掉,不想为此退出去включены配置界面
	public class VisCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "vis";
		public override string Description => "Переключение отладочных слоёв: /vis off отключает все наложения (для записи видео)";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			if (args.Length == 0)
			{
				caller.Reply($"Отладочные слои сейчас {(PathVisSystem.Enabled ? "включены" : "выключены")}. Используй /vis on или /vis off");
				return;
			}
			PathVisSystem.Enabled = args[0] != "off" && args[0] != "0";
			caller.Reply(PathVisSystem.Enabled ? "Отладочные слои включены." : "Отладочные слои выключены.");
			caller.Reply("(Изменение действует только в этой сессии. Для постоянного изменения открой настройки мода.)");
		}
	}
}
