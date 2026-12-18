namespace TerraBlind
{
	// Jev 版分诊。还没拿到 key,Pick 现在一律落到 baseline --
	// 问题措辞和阈值先钉在这里,等 key 到了只要填 Ask()
	public class JevTriage : IStuckTriage
	{
		// 低于这个就不信它,走 baseline。Choice 的 confidence 是分布集中度,不是"对不对"
		public const float MinConfidence = 0.6f;
		// 问题 id 不发给模型,措辞要自带完整含义
		public const string QuestionId = "stuck_rung";

		readonly IStuckTriage _fallback = new BaselineTriage();

		// 问题定义。criteria 的 key 和 Rung 一一对应,Unknown 是文档要求的 no-match 出口。
		// 【这段措辞要人过一遍】:文档自己说 agents aren't great at writing questions
		public static string QuestionJson()
			=> "{\"type\":\"choice\""
			 + ",\"instructions\":\"Автоматический игрок в Terraria застрял: жадный поиск пути не находит действия, которое уменьшает стоимость пути."
			 + "Потенциал — оценочная стоимость пути до цели: чем он ниже, тем ближе цель. По текущей обстановке выбери наиболее подходящий следующий шаг.\""
			 + ",\"criteria\":{"
			 + "\"AstarEscape\":\"Попросить A* найти короткий путь наружу. Подходит, когда выход возможен, но сначала приходится обходить препятствие или временно удаляться от цели.\","
			 + "\"DigFootBlock\":\"Под ногами находится блок, который текущая кирка не может сломать и который перекрывает путь вниз. Сместиться в сторону на одну клетку.\","
			 + "\"Commit\":\"Выбрать ближайшую клетку со значительно меньшей стоимостью и двигаться к ней, не отступая из-за промежуточного ухудшения. Подходит для локальных ловушек поиска.\","
			 + "\"WalledIn\":\"Персонаж действительно окружён непроходимыми блоками. Выбирай только если все стороны закрыты материалами, которые нельзя добыть.\","
			 + "\"Unknown\":\"Ни один вариант не подходит\"}}";

		public TriageResult Pick(in StuckScene s)
		{
			// 没接上之前不假装有判断。返回 baseline 的结果,行为和现在完全一致
			return _fallback.Pick(in s);
		}
	}
}
