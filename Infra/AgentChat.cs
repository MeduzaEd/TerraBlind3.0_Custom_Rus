using System.Collections.Concurrent;
using Terraria;
using Terraria.ModLoader;
using Terraria.GameContent;

namespace TerraBlind
{
	public class AgentChatCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "tb";
		public override string Description => "Отправить команду ИИ-агенту TerraBlind";
		public override string Usage => "/tb <команда>";

		public override void Action(CommandCaller caller, string input, string[] args)
		{
			string text = string.Join(" ", args);
			if (string.IsNullOrWhiteSpace(text)) { caller.Reply("Использование: /tb <команда>"); return; }
			AgentChat.Display($"<you → TB> {text}", 120, 200, 255);
			DiagLog.Write($"[agent] instruction: {text}");
			if (CompanionExecutor.TryHandleNaturalCommand(text, caller.Player?.name ?? "local", out string directReply)) { AgentChat.Display($"<TB> {directReply}", 90, 230, 120); return; }
			if (Config.I.AgentEnabled) { NativeAgent.Submit(text); return; }
			AgentChat.Instructions.Enqueue(text);
			DiagLog.Write($"[agent] instruction queued: {text}");
			// push it as an event too, so the agent reacts instantly instead of polling /instruction
			HttpServerSystem.PushEvent("instruction", "{\"text\":\"" + HttpServerSystem.JsonEscPublic(text) + "\"}");
		}
	}

	public class AgentChat : ModSystem
	{
		public static readonly ConcurrentQueue<string> Instructions = new();
		static readonly ConcurrentQueue<(string text, bool bot)> _say = new();

		// bot=true — системное сообщение о ходе скрипта; false — текст модели. Цвета различаются.
		public static void Say(string text, bool bot = false)
        {
            string clean = AgentConversation.VisibleText(text ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(clean)) _say.Enqueue((clean, bot));
        }

		public static void Display(string text, byte r = 255, byte g = 255, byte b = 255)
		{
			int width = System.Math.Max(100, System.Math.Min(700, (int)(Main.screenWidth / Main.UIScale) - 40));
			var lines = Utils.WordwrapString(text, FontAssets.MouseText.Value, width, text.Length + 1, out _);
			foreach (string line in lines)
				if (line != null) Main.NewText(line, r, g, b);
		}

		public override void PostUpdateEverything()
		{
			while (_say.TryDequeue(out var t))
			{
				if (AgentNetwork.RelayAgentReply(t.text)) continue;
				if (t.bot) Display($"<TB> {t.text}", 140, 170, 200);
				else Display($"<TB> {t.text}", 90, 230, 120);
			}
		}

		public override void OnWorldUnload()
		{
			while (_say.TryDequeue(out _)) { }
			while (Instructions.TryDequeue(out _)) { }
		}
	}
}
