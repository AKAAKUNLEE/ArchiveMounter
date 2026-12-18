using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ArchiveMounter.App.Services;
using ArchiveMounter.Core.Archive;
using ArchiveMounter.Core.Config;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.App
{
    public partial class App : Application
    {
        private Mutex _instanceMutex;
        public static AppPaths Paths { get; private set; }
        public static AppSettings Settings { get; private set; }
        public static SevenZipEngine Engine { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            // 单实例判定必须先于 base.OnStartup 之前的任何重活；异常也要可见
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
                Crash(args.ExceptionObject as Exception, "AppDomain");
            DispatcherUnhandledException += (s, args) =>
            {
                Crash(args.Exception, "Dispatcher");
                args.Handled = true;
            };

            try
            {
                base.OnStartup(e);

                Paths = AppPaths.Resolve();
                Directory.CreateDirectory(Paths.DataDir);

                _instanceMutex = new Mutex(true, @"Global\ArchiveMounter-SingleInstance", out bool created);
                if (!created)
                {
                    MessageBox.Show("ArchiveMounter 已经在运行。", "ArchiveMounter", MessageBoxButton.OK, MessageBoxImage.Information);
                    Shutdown(0);
                    return;
                }

                Settings = AppSettings.Load(Paths.SettingsFile);
                FileLog.Init(Paths.LogDirectory, Settings.LogLevel);

                // 引擎定位：程序目录 → 程序目录 tools\7zip → 数据目录 toolchains\7zip（便携包）
                // 再回退到 SevenZipEngine.Detect（用户自定义路径 / 系统安装的 7-Zip）
                string engineExe = null;
                string engineRoot = BundledEngine.LocateEngineRoot(Paths.DataDir);
                if (engineRoot != null)
                    engineExe = System.IO.Path.Combine(engineRoot, "7z.exe");
                else
                    engineExe = SevenZipEngine.Detect(Settings.SevenZipPath, Settings.PreferBundledSevenZip, Paths.Root);

                Engine = new SevenZipEngine(engineExe);
                FileLog.Info("启动完成 | data=" + Paths.DataDir + " | 7z=" + (engineExe ?? "<未找到>"));

                // 命令行：ArchiveMounter.exe [--mount] [--tray] <归档路径>  —— 支持资源管理器“打开方式”
                var cli = CommandLine.Parse(e.Args);

                var win = new MainWindow(cli.ArchivePath, cli.MountImmediately);
                MainWindow = win;
                win.Show();

                // --tray：开机自启/后台驻留，不打扰用户
                if (cli.StartInTray)
                {
                    win.PrepareTrayStart();
                    win.HideToTray();
                }
            }
            catch (Exception ex)
            {
                Crash(ex, "Startup");
                Shutdown(1);
            }
        }



        private static void Crash(Exception ex, string where)
        {
            string msg = "[" + where + "] " + (ex == null ? "未知异常" : ex.ToString());
            try { FileLog.Error("未处理异常 " + where, ex); } catch { }
            try
            {
                string dir = Paths != null && !string.IsNullOrEmpty(Paths.DataDir)
                    ? Paths.DataDir
                    : Path.Combine(AppContext.BaseDirectory, "data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine);
            }
            catch { }
            MessageBox.Show(msg, "ArchiveMounter 发生错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { Settings?.Save(); } catch { }
            try { _instanceMutex?.ReleaseMutex(); } catch { }
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }

    /// <summary>
    /// 便携布局：程序根目录下的 data\ 存放设置、日志、sessions、overlay、备份。
    /// 若根目录不可写（只读介质/受保护目录），回退到 %LOCALAPPDATA%\ArchiveMounter。
    /// </summary>
    public class AppPaths
    {
        public string Root { get; set; }
        public string DataDir { get; set; }
        public string LogDirectory { get; set; }
        public string SessionsDir { get; set; }
        public string BackupsDir { get; set; }
        public string OverlayDir { get; set; }
        public string SettingsFile { get; set; }

        /// <summary>镜像另存工作区（同名 zip/7z 档位，最多 3 档）。</summary>
        public string MirrorDir { get; set; }

        public static AppPaths Resolve()
        {
            string baseDir = AppContext.BaseDirectory;
            string data = ResolveDataOverride();
            if (string.IsNullOrEmpty(data))
                data = Path.Combine(baseDir, "data");
            if (!CanWrite(data))
            {
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArchiveMounter");
                Directory.CreateDirectory(data);
            }
            return new AppPaths
            {
                Root = baseDir,
                DataDir = data,
                LogDirectory = Path.Combine(data, "logs"),
                SessionsDir = Path.Combine(data, "sessions"),
                BackupsDir = Path.Combine(data, "backups"),
                OverlayDir = Path.Combine(data, "overlay"),
                MirrorDir = Path.Combine(data, "mirrors"),
                SettingsFile = Path.Combine(data, "settings.json")
            };
        }

        /// <summary>
        /// 便携包场景：外壳 launcher 用 <c>AM_DATA_DIR</c> 环境变量（或 <c>--data-dir=path</c> 参数）
        /// 把数据目录钉到包根的 data\，避免程序装进 versions\&lt;ver&gt;\ 后数据跟着版本走、升级即丢。
        /// 两者都没有则返回 null，回退到程序目录 data\。
        /// </summary>
        private static string ResolveDataOverride()
        {
            try
            {
                string v = Environment.GetEnvironmentVariable("AM_DATA_DIR");
                if (string.IsNullOrWhiteSpace(v))
                {
                    var args = Environment.GetCommandLineArgs();
                    foreach (var a in args)
                    {
                        if (a != null && a.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
                        {
                            v = a.Substring("--data-dir=".Length).Trim('"');
                            break;
                        }
                    }
                }
                if (string.IsNullOrWhiteSpace(v)) return null;
                return Path.GetFullPath(v.Trim().Trim('"'));
            }
            catch { return null; }
        }

        private static bool CanWrite(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".write-probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
