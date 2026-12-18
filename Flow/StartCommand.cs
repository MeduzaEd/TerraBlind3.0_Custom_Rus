using Terraria.ModLoader;

namespace TerraBlind
{
	// /start, tb 1 的全流程,不经过 python
	public class StartCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "start";
		public override string Description => "Запустить полный сценарий: рубка деревьев → сбор факелов → строительство дома → спуск в преисподнюю → бой со Стеной плоти";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			if (!AgentNetwork.CanAutomate) { caller.Reply("Используй /ai, чтобы отправить команду ИИ-игроку."); return; }
			if (args.Length > 0 && args[0] == "stop")
			{
				StartRun.Stop();
				caller.Reply("Остановлено.");
				return;
			}
			if (!StartRun.Start(out string why)) caller.Reply($"Не удалось запустить: {why}");
			else caller.Reply("Начинаю выполнение.");
		}
	}
}
