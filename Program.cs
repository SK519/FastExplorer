using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FastExplorer
{
    public static class Program
    {
        private const string MutexName = "FastExplorer_SingleInstance_Mutex_Global";
        private const string PipeName = "FastExplorer_SingleInstance_Pipe_Global";

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);
        private const int ASFW_ANY = -1;

        [System.Diagnostics.Conditional("DEBUG")]
        private static void LogLaunch(string message)
        {
            // Debug build only
        }

        [STAThread]
        public static void Main(string[] args)
        {
            // ヘッドレス管理者ワーカーモード (--elevated-op): WinUI を起動せず即座にファイル操作を実行して終了
            if (args.Length >= 2 && string.Equals(args[0], FastExplorer.Services.ElevatedOperationRunner.CommandLineSwitch, StringComparison.OrdinalIgnoreCase))
            {
                int exitCode = FastExplorer.Services.ElevatedOperationRunner.ExecuteHeadlessFromFile(args[1]);
                Environment.Exit(exitCode);
                return;
            }

            FastExplorer.Helpers.StartupProfiler.Initialize(args);

            string[] fullCmdArgs = Environment.GetCommandLineArgs();

            using var mutex = new Mutex(true, MutexName, out bool isFirstInstance);

            if (!isFirstInstance)
            {
                // 既に起動中のプロセスが存在する場合: Named Pipe で引数を送信して即座に終了
                try
                {
                    if (!App.HasExitFlag(fullCmdArgs) && !App.HasBackgroundFlag(fullCmdArgs))
                    {
                        AllowSetForegroundWindow(ASFW_ANY);
                    }
                    using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                    client.Connect(500);
                    using var writer = new StreamWriter(client, Encoding.UTF8);
                    string payload = string.Join("\n", fullCmdArgs);
                    writer.WriteLine(payload);
                    writer.Flush();
                }
                catch
                {
                }
                return;
            }

            if (App.HasExitFlag(fullCmdArgs))
            {
                return;
            }

            // Multicore JIT (2回目以降の起動時 JIT コストをマルチコア並列化で短縮)
            try
            {
                string profileDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FastExplorer",
                    "JitProfile");
                Directory.CreateDirectory(profileDir);
                System.Runtime.ProfileOptimization.SetProfileRoot(profileDir);
                System.Runtime.ProfileOptimization.StartProfile("Startup.profile");
            }
            catch
            {
            }

            WinRT.ComWrappersSupport.InitializeComWrappers();

            // WinUI 3 初期化の裏で config.json 読込・初期フォルダー・壁紙の並列プリフェッチを開始
            StartStartupPrefetch(fullCmdArgs);

            // メインインスタンス: Named Pipe サーバーをバックグラウンドでリッスン
            StartPipeServer();

            FastExplorer.Helpers.StartupProfiler.Mark("BeforeApplicationStart");
            Microsoft.UI.Xaml.Application.Start((p) =>
            {
                var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                    Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                System.Threading.SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }

        private static void StartStartupPrefetch(string[] fullCmdArgs)
        {
            Task.Run(() =>
            {
                try
                {
                    var cfg = Services.ConfigService.Current;
                    if (App.HasBackgroundFlag(fullCmdArgs))
                    {
                        return;
                    }
                    Services.WallpaperService.StartStartupPrefetch(cfg.Ui);
                    string? candidatePath = null;
                    for (int i = 1; i < fullCmdArgs.Length; i++)
                    {
                        string clean = fullCmdArgs[i].Trim('"', '\'', ' ');
                        if (string.IsNullOrEmpty(clean) || clean.StartsWith('-')) continue;
                        if (clean.Equals("--profile-startup", StringComparison.OrdinalIgnoreCase)) continue;
                        if (clean.Contains("/select", StringComparison.OrdinalIgnoreCase))
                        {
                            candidatePath = null;
                            break;
                        }
                        if (Directory.Exists(clean))
                        {
                            candidatePath = clean;
                        }
                        break;
                    }

                    string targetPath = candidatePath ?? cfg.Startup.DefaultPath;
                    if (!string.IsNullOrWhiteSpace(targetPath) &&
                        !targetPath.Equals("Home", StringComparison.OrdinalIgnoreCase))
                    {
                        NavigationTabItem.PrefetchPathOnStartup(targetPath);
                    }
                }
                catch
                {
                    // ignored
                }
            });
        }

        private static void StartPipeServer()
        {
            Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            NamedPipeServerStream.MaxAllowedServerInstances,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                        await server.WaitForConnectionAsync();

                        using var reader = new StreamReader(server, Encoding.UTF8);
                        var receivedLines = new System.Collections.Generic.List<string>();
                        string? line;
                        int lineCount = 0;
                        while ((line = await reader.ReadLineAsync()) != null)
                        {
                            if (line.Length > 4096) line = line[..4096];
                            receivedLines.Add(line);
                            if (++lineCount >= 50) break;
                        }

                        if (receivedLines.Count > 0)
                        {
                            App.HandleRemoteActivation(receivedLines.ToArray());
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Program] PipeServer error: {ex.Message}");
                        await Task.Delay(500);
                    }
                }
            });
        }
    }
}
