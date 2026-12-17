using System;
using System.IO;
using System.Text;

namespace ArchiveMounter.Core.Logging
{
    public enum LogLevel
    {
        Debug = 0,
        Info = 1,
        Warn = 2,
        Error = 3,
        Off = 4
    }

    /// <summary>
    /// 轻量滚动日志。线程安全，单文件，超过阈值重命名轮转。
    /// </summary>
    public static class FileLog
    {
        private static readonly object Gate = new object();
        private static string _dir;
        private static LogLevel _level = LogLevel.Info;
        private const long MaxSize = 4L * 1024 * 1024;

        public static string LogDirectory => _dir;
        public static string CurrentFile => _dir == null ? null : Path.Combine(_dir, "mounter.log");

        public static void Init(string dir, LogLevel level)
        {
            lock (Gate)
            {
                _dir = dir;
                _level = level;
                try { Directory.CreateDirectory(dir); } catch { }
            }
            Info("日志系统就绪，级别=" + level);
        }

        public static void SetLevel(LogLevel level)
        {
            lock (Gate) { _level = level; }
        }

        public static void Debug(string msg) => Write(LogLevel.Debug, msg);
        public static void Info(string msg) => Write(LogLevel.Info, msg);
        public static void Warn(string msg) => Write(LogLevel.Warn, msg);

        public static void Error(string msg, Exception ex = null)
        {
            if (ex == null) { Write(LogLevel.Error, msg); return; }
            Write(LogLevel.Error, msg + " | " + ex.GetType().Name + ": " + ex.Message);
            Write(LogLevel.Error, ex.StackTrace ?? string.Empty);
        }

        private static void Write(LogLevel level, string msg)
        {
            lock (Gate)
            {
                if (_dir == null || level < _level || _level == LogLevel.Off) return;
                try
                {
                    string file = Path.Combine(_dir, "mounter.log");
                    Rotate(file);
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + Tag(level) + "] " + msg + Environment.NewLine;
                    File.AppendAllText(file, line, Encoding.UTF8);
                }
                catch
                {
                    // 日志失败不得影响主流程
                }
            }
        }

        private static void Rotate(string file)
        {
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || fi.Length < MaxSize) return;
                string bak = Path.Combine(_dir, "mounter.1.log");
                if (File.Exists(bak)) File.Delete(bak);
                File.Move(file, bak);
            }
            catch { }
        }

        private static string Tag(LogLevel l)
        {
            switch (l)
            {
                case LogLevel.Debug: return "DBG";
                case LogLevel.Info: return "INF";
                case LogLevel.Warn: return "WRN";
                case LogLevel.Error: return "ERR";
                default: return "???";
            }
        }
    }
}
