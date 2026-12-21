using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("XiaoXiDeltaGC")]
[assembly: AssemblyDescription("晓夕洲GC检测工具 — 《三角洲行动》GC 延迟分析与实时监测工具")]
[assembly: AssemblyProduct("XiaoXiDeltaGC")]
[assembly: AssemblyVersion("3.2.0.0")]
[assembly: AssemblyFileVersion("3.2.0.0")]

namespace XiaoXiDeltaGC
{
    internal static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();

        private const int ATTACH_PARENT_PROCESS = -1;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 && IsCliMode(args))
            {
                return RunCli(args);
            }

            string initialPath = null;
            bool startHud = false;
            bool enableApi = true;
            bool strictApiPort = false;
            int apiPort = AgentApiServer.DefaultPort;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (a.Equals("--hud", StringComparison.OrdinalIgnoreCase)) startHud = true;
                    else if (a.Equals("--no-api", StringComparison.OrdinalIgnoreCase)) enableApi = false;
                    else if (a.StartsWith("--api-port=", StringComparison.OrdinalIgnoreCase))
                    {
                        int p;
                        if (int.TryParse(a.Substring("--api-port=".Length), out p) && p >= 1024 && p <= 65535)
                        {
                            apiPort = p;
                            strictApiPort = true;
                        }
                    }
                    else if (a.Equals("--api-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        int p;
                        if (int.TryParse(args[++i], out p) && p >= 1024 && p <= 65535)
                        {
                            apiPort = p;
                            strictApiPort = true;
                        }
                    }
                    else if (!a.StartsWith("-") && (File.Exists(a) || Directory.Exists(a))) initialPath = a;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(initialPath, startHud, apiPort, enableApi, strictApiPort));
            return 0;
        }

        private static bool IsCliMode(string[] args)
        {
            foreach (var a in args)
            {
                if (a.Equals("--analyze", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--compare", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--help", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("-h", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("/?", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static int RunCli(string[] args)
        {
            bool attached = false;
            if (!Console.IsOutputRedirected)
            {
                attached = AttachConsole(ATTACH_PARENT_PROCESS);
            }

            try
            {
                string targetPath = null;
                string csvOut = null;
                string mdOut = null;
                bool compare = false;
                bool help = false;

                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase) || a == "/?")
                    {
                        help = true;
                    }
                    else if (a.Equals("--utf8", StringComparison.OrdinalIgnoreCase))
                    {
                        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
                        if (Console.IsOutputRedirected)
                        {
                            try
                            {
                                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                            }
                            catch { }
                        }
                    }
                    else if (a.Equals("--compare", StringComparison.OrdinalIgnoreCase))
                    {
                        compare = true;
                    }
                    else if (a.Equals("--analyze", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                    {
                        targetPath = args[++i];
                    }
                    else if (a.StartsWith("--analyze=", StringComparison.OrdinalIgnoreCase))
                    {
                        targetPath = a.Substring("--analyze=".Length).Trim('"');
                    }
                    else if (a.Equals("--csv", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        csvOut = args[++i];
                    }
                    else if (a.StartsWith("--csv=", StringComparison.OrdinalIgnoreCase))
                    {
                        csvOut = a.Substring("--csv=".Length).Trim('"');
                    }
                    else if (a.Equals("--md", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        mdOut = args[++i];
                    }
                    else if (a.StartsWith("--md=", StringComparison.OrdinalIgnoreCase))
                    {
                        mdOut = a.Substring("--md=".Length).Trim('"');
                    }
                    else if (!a.StartsWith("-") && targetPath == null)
                    {
                        targetPath = a;
                    }
                }

                if (help)
                {
                    Console.WriteLine("XiaoXiDeltaGC v3.2.0 - 晓夕洲GC检测工具（x64 · 游戏日志分析）");
                    Console.WriteLine("用法:");
                    Console.WriteLine("  XiaoXiDeltaGC.exe                             启动图形界面（默认开启本地 Agent HTTP API: 127.0.0.1:19731）");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --hud                       启动图形界面并打开置顶浮窗");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --api-port=19731            指定本地 Agent HTTP API 端口");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --no-api                    启动图形界面且关闭本地 Agent HTTP API");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --analyze <路径>            分析指定 .log / .zip / .7z / .rar / 日志目录");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --analyze <路径> --compare  输出多会话横向对比 Markdown 表");
                    Console.WriteLine("  XiaoXiDeltaGC.exe --analyze <路径> --csv <out.csv> --md <out.md>");
                    return 0;
                }

                if (string.IsNullOrEmpty(targetPath))
                {
                    var dirs = LogDiscovery.AutoDetectLogDirs();
                    if (dirs.Count == 0)
                    {
                        Console.Error.WriteLine("未自动检测到三角洲日志目录，请通过 --analyze <路径> 指定 .log / .zip / 目录。");
                        return 2;
                    }
                    targetPath = dirs[0];
                }

                if (!File.Exists(targetPath) && !Directory.Exists(targetPath))
                {
                    Console.Error.WriteLine("路径不存在: " + targetPath);
                    return 3;
                }

                var sessions = GcLogLoader.LoadPath(targetPath, null, CancellationToken.None);
                if (sessions.Count == 0)
                {
                    Console.Error.WriteLine("未在目标路径中找到有效的三角洲日志: " + targetPath);
                    return 4;
                }

                string mdOutput;
                if (compare || sessions.Count > 1)
                {
                    mdOutput = ReportExporter.BuildComparisonMarkdown(sessions);
                    if (sessions.Count == 1) mdOutput = ReportExporter.BuildSessionMarkdown(sessions[0]);
                }
                else
                {
                    mdOutput = ReportExporter.BuildSessionMarkdown(sessions[0]);
                }

                Console.WriteLine(mdOutput);

                // Pick best session for single-session CSV/MD if needed
                var best = sessions.FirstOrDefault(s => s.Game30sStats != null && s.Game30sStats.Count >= 3)
                    ?? sessions.FirstOrDefault(s => s.GameAllStats != null && s.GameAllStats.Count > 0)
                    ?? sessions[0];

                if (!string.IsNullOrEmpty(mdOut))
                {
                    File.WriteAllText(mdOut, compare && sessions.Count > 1 ? mdOutput : ReportExporter.BuildSessionMarkdown(best), new UTF8Encoding(false));
                    Console.WriteLine("已写入 Markdown 报告: " + mdOut);
                }
                if (!string.IsNullOrEmpty(csvOut))
                {
                    ReportExporter.ExportCsv(best, csvOut);
                    Console.WriteLine("已写入 CSV 明细: " + csvOut);
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("执行失败: " + ex.Message);
                return 1;
            }
            finally
            {
                if (attached) FreeConsole();
            }
        }
    }
}
