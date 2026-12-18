using System;
using System.IO;
using Terraria;

namespace TerraBlind
{
    // Для каждой игровой сессии используется отдельная папка журналов.
    // Это не позволяет смешивать события разных заходов в мир.
    public static class LogRoot
    {
        static string _dir;

        // Корневая папка журналов определяется через Main.SavePath.
        public static string Root => Path.Combine(Main.SavePath, "TerraBlindLogs");

        public static string Dir
        {
            get
            {
                if (_dir != null) return _dir;
                try
                {
                    string root = Root;
                    _dir = Path.Combine(root, DateTime.Now.ToString("MMdd_HHmmss"));
                    Directory.CreateDirectory(_dir);
                    Point(root, _dir);
                }
                catch
                {
                    _dir = "";
                }
                return _dir;
            }
        }

        // latest указывает на папку текущей сессии.
        // Если Windows не разрешает работать с символической ссылкой,
        // сохраняем фактический путь в latest.txt. Ошибка не влияет на запись логов.
        static void Point(string root, string target)
        {
            string link = Path.Combine(root, "latest");
            string pointer = Path.Combine(root, "latest.txt");
            try
            {
                var directory = new DirectoryInfo(link);
                if (Directory.Exists(link) || directory.LinkTarget != null)
                {
                    if (directory.LinkTarget != null)
                        directory.Delete(); // Удаляем ссылку на каталог, а не сам каталог назначения.
                    else
                    {
                        File.WriteAllText(pointer, target);
                        return; // Не удаляем обычный каталог пользователя.
                    }
                }
                else if (File.Exists(link))
                {
                    var file = new FileInfo(link);
                    if (file.LinkTarget != null)
                        file.Delete();
                    else
                    {
                        File.WriteAllText(pointer, target);
                        return; // Не удаляем обычный файл пользователя.
                    }
                }

                Directory.CreateSymbolicLink(link, target);
                try
                {
                    if (File.Exists(pointer)) File.Delete(pointer);
                }
                catch { }
            }
            catch
            {
                // Неудача при обновлении latest не должна ломать вход в мир или запись логов.
                try { File.WriteAllText(pointer, target); } catch { }
            }
        }

        // При загрузке мира следующая запись создаёт новую папку сессии.
        public static void NewSession()
        {
            _dir = null;
            DiagLog.ResetPaths();
            EventLog.ResetPaths();
        }
    }

    public class LogRootSystem : Terraria.ModLoader.ModSystem
    {
        public override void OnWorldLoad() => LogRoot.NewSession();
    }
}
