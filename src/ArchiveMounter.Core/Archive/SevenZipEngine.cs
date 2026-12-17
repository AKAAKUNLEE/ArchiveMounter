using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArchiveMounter.Core.Logging;

namespace ArchiveMounter.Core.Archive
{
    public class SevenZipRunResult
    {
        public int ExitCode { get; set; }
        public string StdOut { get; set; }
        public string StdErr { get; set; }
        public bool Success => ExitCode == 0 && !HasHardError;
        public string Message => (StdErr ?? string.Empty).Trim().Length > 0 ? StdErr.Trim() : (StdOut ?? string.Empty).Trim();

        /// <summary>7z 有时以 0 退出但输出 Error/Warning（如部分条目加密跳过），需判读 stderr。</summary>
        private bool HasHardError =>
            (StdErr ?? string.Empty).IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase) >= 0 ||
            (StdErr ?? string.Empty).IndexOf("Cannot open", StringComparison.OrdinalIgnoreCase) >= 0;

        public string Tail(int lines)
        {
            string text = (StdOut ?? string.Empty);
            var arr = text.Replace("\r\n", "\n").Split('\n');
            int start = Math.Max(0, arr.Length - lines);
            var sb = new StringBuilder();
            for (int i = start; i < arr.Length; i++) sb.AppendLine(arr[i]);
            return sb.ToString().Trim();
        }
    }

    /// <summary>
    /// 7-Zip 命令行封装：定位引擎、列目录(-slt)、校验(t)、增量更新(u)、删条目(d)、单条目展开(e)。
    /// 所有对外方法均为异步 + 超时保护 + 取消支持。
    /// </summary>
    public class SevenZipEngine
    {
        private readonly string _exe;
        private readonly int _timeoutMs;

        public string ExePath => _exe;
        public bool Available => _exe != null;

        /// <summary>引擎所在目录（7z.dll 必须同目录）。</summary>
        public string ExeDirectory => _exe == null ? null : Path.GetDirectoryName(_exe);

        public SevenZipEngine(string exePath, int timeoutMs = 0)
        {
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)) _exe = exePath;
            _timeoutMs = timeoutMs <= 0 ? 24 * 60 * 60 * 1000 : timeoutMs;
        }

        /// <summary>
        /// 引擎定位。查找顺序：设置指定 → 随包(tools\7zip 等) → 系统安装目录 → 应用目录。
        /// </summary>
        public static string Detect(string preferred, bool preferBundled, string baseDir)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(preferred)) candidates.Add(preferred);
            if (preferBundled && !string.IsNullOrEmpty(baseDir))
            {
                candidates.Add(Path.Combine(baseDir, "tools", "7zip", "7z.exe"));
                candidates.Add(Path.Combine(baseDir, "7zip", "7z.exe"));
                candidates.Add(Path.Combine(baseDir, "7z.exe"));
            }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "tools", "7zip", "7z.exe"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "7z.exe"));

            foreach (var c in candidates)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return Path.GetFullPath(c);
                }
                catch { }
            }
            return null;
        }

        public Task<SevenZipRunResult> RunAsync(string arguments, CancellationToken ct = default)
        {
            return RunAsync(arguments, ct, null);
        }

        /// <summary>
        /// 执行 7z。workingDirectory 非空时作为子进程当前目录（u 的归档内路径推演依赖它）。
        /// <para>兼容旧签名：第二个参数为 CancellationToken。</para>
        /// </summary>
        public Task<SevenZipRunResult> RunAsync(string arguments, string workingDirectory)
        {
            return RunAsync(arguments, CancellationToken.None, workingDirectory);
        }

        public Task<SevenZipRunResult> RunAsync(string arguments, CancellationToken ct, string workingDirectory)
        {
            return RunAsync(arguments, ct, workingDirectory, true);
        }

        /// <summary>
        /// utf8Input=false 时不追加 -scs（stdin 编码开关）：写入类命令带上它会尝试读 stdin 而挂起。
        /// </summary>
        public async Task<SevenZipRunResult> RunAsync(string arguments, CancellationToken ct, string workingDirectory, bool utf8Input)
        {
            if (_exe == null) throw new InvalidOperationException("未找到 7z.exe，请在设置中指定压缩引擎路径。");

            var psi = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = !string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory)
                    ? workingDirectory
                    : (Path.GetDirectoryName(_exe) ?? Environment.CurrentDirectory)
            };
            // -scsUTF-8 只作用于「列表文件」输入；控制台/标准输出必须用 -sccUTF-8，
            // 否则中文系统下输出走 OEM 代码页（CP936），中文条目名会是乱码。
            psi.Arguments = EnsureConsoleUtf8(arguments, utf8Input);

            FileLog.Debug("7z (cwd=" + psi.WorkingDirectory + ") " + psi.Arguments);
            using (var p = new Process { StartInfo = psi })
            {
                p.Start();
                // stdin 处理（都踩过坑，务必按此保留）：
                // 1) Close() 会让 7z 读到 EOF 并打印 "Break signaled"（退出码 255）→ 不关；
                // 2) 写入空行又会被 u/d 当成额外的“文件名”，报 System ERROR / 参数错误 → 不写。
                // 所有命令由 PasswordArg 统一决定 -p：无密码归档不带 -p（裸 -p 会让 zip 编码器
                // 走 GetPassword 打印 "Enter password"），加密归档带 -p"xxx"。保持管道打开即可。

                Task<string> tOut = p.StandardOutput.ReadToEndAsync();
                Task<string> tErr = p.StandardError.ReadToEndAsync();

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(_timeoutMs);
                    try
                    {
                        await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        throw new TimeoutException("7z 执行超时或已取消：" + arguments);
                    }
                }

                string stdout = await tOut.ConfigureAwait(false);
                string stderr = await tErr.ConfigureAwait(false);

                var r = new SevenZipRunResult
                {
                    ExitCode = p.ExitCode,
                    StdOut = stdout,
                    StdErr = stderr
                };
                if (!r.Success) FileLog.Warn("7z 退出码 " + r.ExitCode + ": " + r.Message);
                return r;
            }
        }

        /// <summary>路径加引号（7z 命令行参数）。</summary>
        public static string Q(string path)
        {
            return "\"" + (path ?? string.Empty).TrimEnd('\\') + "\"";
        }

        /// <summary>
        /// 补齐 UTF-8 开关：-sccUTF-8（控制台输出）+ -scsUTF-8（列表文件输入）。
        /// 调用方传入的参数若已含同名开关则不重复追加。
        /// </summary>
        public static string EnsureConsoleUtf8(string arguments)
        {
            return EnsureConsoleUtf8(arguments, true);
        }

        public static string EnsureConsoleUtf8(string arguments, bool utf8Input)
        {
            string args = arguments ?? string.Empty;
            var sb = new StringBuilder();
            if (args.IndexOf("-scc", StringComparison.OrdinalIgnoreCase) < 0) sb.Append(" -sccUTF-8");
            // -scs 同时是 stdin 编码开关：写入类命令带上它会让 7z 尝试读 stdin 而挂起，按需关闭
            if (utf8Input && args.IndexOf("-scs", StringComparison.OrdinalIgnoreCase) < 0) sb.Append(" -scsUTF-8");
            return args + sb;
        }

        /// <summary>
        /// 统一追加 -p。铁律（实测）：空密码不能输出裸 "-p" —— 7z 的 zip/7z 编码器在
        /// passwordIsDefined=true 且密码为空时会进入 GetPassword 打印 "Enter password"
        /// 并等 stdin（无人值守即挂死）；对未加密归档不带 -p 则从不提示。
        /// 加密归档由上层 ListAsync 抛 ArchivePasswordRequiredException 后带真实密码重试。
        /// 密码含空格时裸拼会被拆成多个参数，因此带值一律加引号。
        /// </summary>
        private static string PasswordArg(string password)
        {
            if (string.IsNullOrEmpty(password)) return string.Empty;
            return " -p" + Q(password);
        }

        /// <summary>列出归档条目（-slt 结构化输出）。</summary>
        public async Task<List<ArchiveEntry>> ListAsync(string archivePath, string password, CancellationToken ct = default)
        {
            var r = await ListWithResultAsync(archivePath, password, ct).ConfigureAwait(false);
            if (!r.Success)
            {
                if (LooksLikePasswordRequired(r)) throw new ArchivePasswordRequiredException(archivePath, r.Message);
                throw new IOException("无法读取归档: " + r.Message);
            }
            return ParseSlt(r.StdOut);
        }

        /// <summary>7z 对加密包头/加密条目给出的典型提示（区分“需要密码”与“文件损坏”）。</summary>
        internal static bool LooksLikePasswordRequired(SevenZipRunResult r)
        {
            string text = ((r.StdErr ?? string.Empty) + "\n" + (r.StdOut ?? string.Empty)).ToLowerInvariant();
            return text.Contains("wrong password") ||
                   text.Contains("enter password") ||
                   text.Contains("can not open encrypted") ||
                   text.Contains("cannot open encrypted") ||
                   text.Contains("encrypted archive") ||
                   text.Contains("data error in encrypted");
        }

        /// <summary>列出归档条目并返回原始执行结果（便于诊断加密/损坏）。</summary>
        public Task<SevenZipRunResult> ListWithResultAsync(string archivePath, string password, CancellationToken ct = default)
        {
            string args = "l -slt" + PasswordArg(password) + " " + Q(archivePath);
            return RunAsync(args, ct);
        }

        public static List<ArchiveEntry> ParseSlt(string text)
        {
            var list = new List<ArchiveEntry>();
            if (string.IsNullOrEmpty(text)) return list;

            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            bool inArchiveSection = false;
            ArchiveEntry cur = null;

            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                if (line.StartsWith("----------", StringComparison.Ordinal))
                {
                    inArchiveSection = true;
                    if (cur != null) { Finalize(cur, list); cur = null; }
                    continue;
                }
                if (!inArchiveSection) continue;
                if (line.Length == 0)
                {
                    if (cur != null) { Finalize(cur, list); cur = null; }
                    continue;
                }
                int eq = line.IndexOf(" = ", StringComparison.Ordinal);
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 3).Trim();

                if (key.Equals("Path", StringComparison.OrdinalIgnoreCase))
                {
                    if (cur != null) Finalize(cur, list);
                    cur = new ArchiveEntry { InsidePath = val.Replace('/', '\\') };
                    continue;
                }
                if (cur == null) continue;
                switch (key.ToLowerInvariant())
                {
                    case "size":
                        long sz;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out sz)) cur.Size = sz;
                        break;
                    case "packed size":
                        long ps;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out ps)) cur.PackedSize = ps;
                        break;
                    case "modified":
                        cur.ModifiedUtc = ParseSevenZipTime(val);
                        break;
                    case "created":
                        cur.CreatedUtc = ParseSevenZipTime(val);
                        break;
                    case "attributes":
                        if (val.Length > 0) cur.AttributesRaw = val;
                        break;
                    case "crc":
                        cur.Crc = val;
                        break;
                    case "folder":
                        cur.IsDirectoryFlag = val == "+";
                        break;
                    case "encrypted":
                        cur.EncryptedFlag = val == "+";
                        break;
                }
            }
            if (cur != null) Finalize(cur, list);
            return list;
        }

        private static void Finalize(ArchiveEntry e, List<ArchiveEntry> list)
        {
            string raw = (e.InsidePath ?? string.Empty).Replace('/', '\\');
            string trimmed = raw.TrimEnd('\\');
            if (trimmed.Length == 0) return;

            var a = ParseAttributes(e.AttributesRaw);
            // 注意：7z -slt 对目录只给 "Attributes = D"，不给 Folder 字段；
            // 对文件则给 "Attributes = A" 或 "A_ -rw-r--r--"。因此目录判定要同时看三处。
            bool dir = e.IsDirectoryFlag
                       || raw.EndsWith("\\", StringComparison.Ordinal)
                       || (a & 0x10u) != 0;

            e.InsidePath = trimmed;
            e.PathKey = PathUtil.Key(trimmed);
            e.IsDirectory = dir;
            e.Attributes = a == 0 ? (dir ? 0x10u : 0x80u) : a;
            list.Add(e);
        }

        /// <summary>
        /// 解析 7z -slt 的时间字段。7z 输出为本地时间且无时区标记，
        /// 统一标记 Kind=Local 并存为 Utc（便于与 Dokan 的 UTC 语义对齐）。
        /// </summary>
        public static DateTime ParseSevenZipTime(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) return default(DateTime);
            DateTime dt;
            if (DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out dt))
            {
                return DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();
            }
            return default(DateTime);
        }

        /// <summary>
        /// 解析 Windows 属性串，例如 "A_ -rw-r--r--"、"D_ drwxr-xr-x"、"RA"、"....A"。
        /// 只取第一段（空格前），并识别 R/H/S/A/D 标记。
        /// </summary>
        public static uint ParseAttributes(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            string v = raw.Trim();
            int sp = v.IndexOf(' ');
            if (sp > 0) v = v.Substring(0, sp);
            v = v.ToUpperInvariant();

            uint a = 0;
            bool hasMarker = false;
            foreach (char c in v)
            {
                switch (c)
                {
                    case 'D': a |= 0x10; hasMarker = true; break;
                    case 'R': a |= 0x01; hasMarker = true; break;
                    case 'H': a |= 0x02; hasMarker = true; break;
                    case 'S': a |= 0x04; hasMarker = true; break;
                    case 'A': a |= 0x20; hasMarker = true; break;
                    default: break;
                }
            }
            return hasMarker ? a : 0;
        }

        /// <summary>
        /// 单条目展开到目标文件。7z 的 e 会把条目平铺到 -o 目录；
        /// 条目名含通配符等特殊字符时通过 -i@列表文件 规避。
        /// 固实压缩包会顺带解压前序块，这是该格式的固有成本。
        /// </summary>
        public async Task ExtractEntryAsync(string archivePath, string insidePath, string outFile, string password, CancellationToken ct = default)
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "am-ex-" + Guid.NewGuid().ToString("N"));
            string outDir = Path.Combine(tmpDir, "out");
            Directory.CreateDirectory(outDir);
            try
            {
                string listFile = Path.Combine(tmpDir, "list.txt");
                File.WriteAllText(listFile, insidePath, new UTF8Encoding(false));

                string args = "e -y -bd" + PasswordArg(password) + " -o" + Q(outDir) +
                              " " + Q(archivePath) + " -i@" + Q(listFile);
                var r = await RunAsync(args, ct).ConfigureAwait(false);
                if (!r.Success) throw new IOException("展开条目失败(" + insidePath + "): " + r.Message);

                string[] files = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
                if (files.Length != 1)
                {
                    // 兜底：改用 x（保留目录结构）再取唯一文件
                    string xDir = Path.Combine(tmpDir, "x");
                    Directory.CreateDirectory(xDir);
                    string args2 = "x -y -bd" + PasswordArg(password) + " -o" + Q(xDir) +
                                   " " + Q(archivePath) + " -i@" + Q(listFile);
                    var r2 = await RunAsync(args2, ct).ConfigureAwait(false);
                    if (!r2.Success) throw new IOException("展开条目失败(" + insidePath + "): " + r2.Message);
                    files = Directory.GetFiles(xDir, "*", SearchOption.AllDirectories);
                }
                if (files.Length == 0) throw new IOException("归档中找不到条目: " + insidePath);

                string dir0 = Path.GetDirectoryName(outFile);
                if (!string.IsNullOrEmpty(dir0)) Directory.CreateDirectory(dir0);
                if (File.Exists(outFile)) File.Delete(outFile);
                File.Move(files[0], outFile);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        /// <summary>整体展开（用于不支持 seek 的格式或索引回退）。</summary>
        public async Task ExtractAllAsync(string archivePath, string outDir, string password, CancellationToken ct = default)
        {
            Directory.CreateDirectory(outDir);
            string args = "x -y -bd" + PasswordArg(password) + " -o" + Q(outDir) + " " + Q(archivePath);
            var r = await RunAsync(args, ct).ConfigureAwait(false);
            if (!r.Success) throw new IOException("解包失败: " + r.Message);
        }

        /// <summary>
        /// 增量回写：把 staging 目录中的内容局部替换进原归档（<c>7z u</c> 只重压变更条目）。
        /// <para>staging 内部必须按归档内相对路径摆放（docs\a.txt → 归档内 docs\a.txt）。</para>
        /// <para>实现要点：子进程工作目录设为 staging，归档路径与输入都用相对名（<c>..\name.zip</c> + <c>*</c>）。</para>
        /// <list type="bullet">
        /// <item>输入用位置通配符 <c>*</c>，7z 以 cwd 为根保留相对路径；绝对路径列表会被截掉公共根目录；</item>
        /// <item>归档路径用相对名 <c>..\name.zip</c>，绝对路径曾出现“参数错误”；</item>
        /// <item>归档不能落在 staging 内部，否则 <c>*</c> 会把归档自己吞进新条目；</item>
        /// <item>空密码不能传裸 <c>-p</c>（会弹 “Enter password” 挂死），只能省略该开关。</item>
        /// </list>
        /// </summary>
        public async Task<SevenZipRunResult> UpdateAsync(string archivePath, string stagingDir, string password, string method = null, CancellationToken ct = default)
        {
            if (!Directory.Exists(stagingDir)) throw new DirectoryNotFoundException("staging 目录不存在: " + stagingDir);
            if (Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories).Length == 0)
                throw new IOException("staging 目录为空: " + stagingDir);

            string stage = Path.GetFullPath(stagingDir).TrimEnd('\\');
            string archive = Path.GetFullPath(archivePath);
            if (archive.StartsWith(stage + "\\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("staging 目录不能包含目标归档: " + stage);

            // 7z 对「位置参数 * + 绝对归档路径」组合会报「参数错误」（实测），
            // 因此把归档路径也转成相对 staging 的相对路径（如 ..\rw.zip）。
            // 跨盘符无法相对化时退回绝对路径（此时不带位置参数 *，行为不变）。
            string archiveArg;
            bool usePositional = true;
            try
            {
                string stageUri = stage + "\\";
                Uri baseUri = new Uri(stageUri);
                Uri archUri = new Uri(archive);
                if (baseUri.IsBaseOf(archUri))
                {
                    string rel = Uri.UnescapeDataString(baseUri.MakeRelativeUri(archUri).ToString()).Replace('/', '\\');
                    archiveArg = rel;
                }
                else
                {
                    archiveArg = archive;
                    usePositional = false;
                }
            }
            catch
            {
                archiveArg = archive;
                usePositional = false;
            }

            // 输入用位置通配符 "*"（cwd = staging）：
            // - 7z 以 staging 为根扫描并保留相对路径（docs\a.txt → 归档内 docs\a.txt）；
            // - 绝对路径列表会被截掉公共根目录导致归档内路径错位，故不再用 -i@ 列表文件；
            // - 不带 -p：空密码的裸 -p 会让 7z 进入 GetPassword 打印"Enter password"并等待 stdin，
            //   无人值守即挂死；未加密归档不带 -p 从不提示。
            // - 压缩方法用 -mm=<method>（如 Copy），绝不能拼成 -m<method>（7z 报「参数错误」）。
            var sb = new StringBuilder();
            sb.Append("u -y -bd").Append(PasswordArg(password));
            if (!string.IsNullOrEmpty(method)) sb.Append(" -mm=").Append(method);
            sb.Append(' ').Append(Q(archiveArg));
            if (usePositional) sb.Append(" *");

            var r = await RunAsync(sb.ToString(), ct, stage, utf8Input: false).ConfigureAwait(false);
            if (!r.Success) throw new IOException("增量回写失败: " + r.Message);
            return r;
        }

        /// <summary>从归档中删除指定条目（列表文件每行一个归档内路径，'\' 分隔）。</summary>
        public async Task<SevenZipRunResult> DeleteEntriesAsync(string archivePath, string listFile, string password, CancellationToken ct = default)
        {
            string args = "d -y -bd -scsUTF-8" + PasswordArg(password) + " " + Q(archivePath) + " -i@" + Q(listFile);
            var r = await RunAsync(args, ct).ConfigureAwait(false);
            if (!r.Success) throw new IOException("删除归档条目失败: " + r.Message);
            return r;
        }

        public async Task<SevenZipRunResult> TestAsync(string archivePath, string password, CancellationToken ct = default)
        {
            string args = "t -bd" + PasswordArg(password) + " " + Q(archivePath);
            return await RunAsync(args, ct).ConfigureAwait(false);
        }

        /// <summary>10 秒短超时探测（用于 UI 状态栏，不阻塞主流程）。</summary>
        public string VersionQuick()
        {
            try
            {
                var psi = new ProcessStartInfo(_exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(_exe) ?? Environment.CurrentDirectory,
                    Arguments = string.Empty
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "未知";
                    string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(10000))
                    {
                        try { p.Kill(true); } catch { }
                    }
                    foreach (var line in text.Split('\n'))
                    {
                        string t = line.Trim();
                        if (t.StartsWith("7-Zip", StringComparison.OrdinalIgnoreCase)) return t;
                    }
                }
            }
            catch { }
            return "未知";
        }

        /// <summary>引擎可用性诊断。</summary>
        public EngineDiagnostics Diagnose()
        {
            var d = new EngineDiagnostics { ExePath = _exe };
            if (_exe == null)
            {
                d.Ok = false;
                d.Message = "未找到 7z.exe（可放入 tools\\7zip\\ 或在设置中指定）";
                return d;
            }
            d.ExeExists = File.Exists(_exe);
            string dll = Path.Combine(Path.GetDirectoryName(_exe) ?? string.Empty, "7z.dll");
            d.DllPath = dll;
            d.DllExists = File.Exists(dll);
            d.Version = VersionQuick();
            try
            {
                var r = RunAsync("i").GetAwaiter().GetResult();
                d.CodecProbeOk = r.Success;
                if (!r.Success) d.Message = "7z i 探测失败: " + r.Message;
            }
            catch (Exception ex)
            {
                d.Message = ex.Message;
            }
            d.Ok = d.ExeExists && d.DllExists && d.CodecProbeOk;
            if (!d.Ok && string.IsNullOrEmpty(d.Message))
                d.Message = d.DllExists ? "7z 自检未通过" : "缺少 7z.dll（RAR/7z 解码依赖）";
            return d;
        }

        /// <summary>
        /// 生成 7z 列表文件内容（UTF-8 无 BOM），用于 -i@/-x@。
        /// 7z 的列表文件要求 '\' 或 '/' 分隔均可，但不接受通配符转义，故直接写原路径。
        /// </summary>
        public static string WriteListFile(string dir, string fileName, IEnumerable<string> paths)
        {
            string p = Path.Combine(dir, fileName);
            var sb = new StringBuilder();
            foreach (var raw in paths)
            {
                string t = (raw ?? string.Empty).Replace('/', '\\').Trim('\\');
                if (t.Length == 0) continue;
                sb.Append(t).Append('\n');
            }
            // 必须 UTF-8 无 BOM：7z 列表文件若带 BOM，首行条目名会被解析成「\uFEFFpath」而匹配不到任何条目，
            // 删除命令会以退出码 7（Nothing to delete）结束却静默不删，导致删除改动「已回写」实则未生效。
            File.WriteAllText(p, sb.ToString(), new UTF8Encoding(false));
            return p;
        }

        /// <summary>
        /// 删除改动的生效校验：回写后归档里若仍能列出这些路径，说明 7z d 未真正删掉（列表文件编码、
        /// 大小写/路径推演差异等），必须报错触发回滚，绝不能把未生效的删除当成成功清掉 journal。
        /// </summary>
        public static List<string> FindStillPresent(List<ArchiveEntry> entries, IEnumerable<string> insidePaths)
        {
            var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entries != null)
            {
                foreach (var e in entries)
                {
                    if (e == null || e.IsDirectory) continue;
                    string k = (e.InsidePath ?? string.Empty).Replace('/', '\\').Trim('\\');
                    if (k.Length > 0) alive.Add(k);
                }
            }
            var left = new List<string>();
            if (insidePaths != null)
            {
                foreach (var raw in insidePaths)
                {
                    string k = (raw ?? string.Empty).Replace('/', '\\').Trim('\\');
                    if (k.Length == 0) continue;
                    if (alive.Contains(k)) left.Add(k);
                }
            }
            return left;
        }
    }

    /// <summary>
    /// 归档需要密码（或密码错误）。UI 借此弹出密码输入框，而不是报“文件已损坏”。
    /// </summary>
    public class ArchivePasswordRequiredException : IOException
    {
        public string ArchivePath { get; private set; }

        public ArchivePasswordRequiredException(string archivePath, string detail)
            : base("归档已加密，需要密码: " + (Path.GetFileName(archivePath) ?? archivePath) +
                   (string.IsNullOrWhiteSpace(detail) ? string.Empty : " | " + detail.Trim()))
        {
            ArchivePath = archivePath;
        }
    }

    public class EngineDiagnostics
    {
        public bool Ok { get; set; }
        public string ExePath { get; set; }
        public bool ExeExists { get; set; }
        public string DllPath { get; set; }
        public bool DllExists { get; set; }
        public string Version { get; set; }
        public bool CodecProbeOk { get; set; }
        public string Message { get; set; }

        public string Describe()
        {
            if (ExePath == null) return Message ?? "未找到 7z.exe";
            return string.Format(CultureInfo.InvariantCulture,
                "{0} | exe={1} dll={2} codec={3}",
                Version ?? "?", ExeExists ? "OK" : "缺失", DllExists ? "OK" : "缺失", CodecProbeOk ? "OK" : "失败");
        }
    }
}
