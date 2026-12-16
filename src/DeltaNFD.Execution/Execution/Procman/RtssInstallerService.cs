using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using DeltaNFD.Backends;
using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

internal sealed class RtssInstallerService
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct TrustFile
	{
		public uint Size;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string Path;

		public nint Handle;

		public nint Subject;
	}

	private struct TrustData
	{
		public uint Size;

		public nint Policy;

		public nint Sip;

		public uint Ui;

		public uint Revocation;

		public uint Choice;

		public nint File;

		public uint State;

		public nint StateData;

		public nint Url;

		public uint Flags;

		public uint Context;

		public nint Signature;
	}

	internal const string PackageSha256 = "9B084A8CB3E53EC1A673894D0B66E22B16C9FD8785636B020B2D422F3F2A820E";

	internal const string ExecutableSha256 = "04F4704CED86A68B650BF87156C02E69160E6C049B576661250250BEEABAA5EF";

	internal const long PackageSize = 17998383L;

	internal const long ExecutableSize = 18078504L;

	internal const string PackageUrl = "https://ftp.nluug.nl/pub/games/PC/guru3d/afterburner/%5BGuru3D%5D-RTSSSetup737Build28314.zip";

	internal const string Publisher = "MICRO-STAR INTERNATIONAL CO., LTD.";

	// The signed 7.3.7 package keeps 7.3.5 in the file version of RTSS.exe.
	internal const string ExpectedMainProgramVersion = "7.3.5.28314";

	private const string RestartRequiredMessage = "Windows 正等待重启清理 RTSS 残留文件，请重启后再安装。";

	private const string PendingName = "RTSS-7.3.7-verified.zip";

	private const string PackageEntry = "RTSSSetup737.exe";

	private const string AttributionEntry = "downloaded_from_www.guru3d.com.txt";

	private readonly string _root;

	private readonly Func<(bool Installed, bool RestartRequired)> _readInstallState;

	private readonly Func<bool> _installerRunning;

	private readonly Func<bool> _isAdministrator;

	private readonly Func<HttpClient> _createClient;

	private readonly Func<string, bool> _verifyTrust;

	private readonly Func<string, Process> _startInstaller;

	private readonly Action<string> _report;

	internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeltaNFD RTSS Installer");

	internal RtssInstallerService(string root, Func<(bool Installed, bool RestartRequired)>? readInstallState = null, Func<HttpClient>? createClient = null, Func<string, bool>? verifyTrust = null, Func<string, Process>? startInstaller = null, Action<string>? report = null, Func<bool>? isAdministrator = null, Func<bool>? installerRunning = null)
	{
		_root = Path.GetFullPath(root);
		_readInstallState = readInstallState ?? RtssInstallation.ReadInstallState;
		_installerRunning = installerRunning ?? new Func<bool>(RtssInstallation.IsInstallerRunning);
		_isAdministrator = isAdministrator ?? new Func<bool>(IsAdministrator);
		_createClient = createClient ?? new Func<HttpClient>(CreateClient);
		_verifyTrust = verifyTrust ?? new Func<string, bool>(VerifyAuthenticode);
		_startInstaller = startInstaller ?? StartSilent;
		_report = report ?? ((Action<string>)delegate
		{
		});
	}

	internal RtssInstallerStatus ReadStatus()
	{
		if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") != null)
		{
			return new RtssInstallerStatus
			{
				DetectionComplete = false,
				Message = "隔离后端测试中不读取真实 RTSS 安装状态或缓存。"
			};
		}
		if (!_isAdministrator())
		{
			return new RtssInstallerStatus
			{
				DetectionComplete = false,
				Message = "读取和验证管理员保护的 RTSS 安装状态需要管理员后端；为保护现有配置，暂不提供安装操作。"
			};
		}
		(bool Installed, bool RestartRequired) installState;
		bool runningInstaller;
		try
		{
			installState = _readInstallState();
			runningInstaller = !installState.Installed && _installerRunning();
		}
		catch (Exception ex)
		{
			return new RtssInstallerStatus
			{
				InstallationDetected = true,
				DetectionComplete = false,
				Message = "RTSS 安装状态读取失败，已禁止重复安装：" + ex.Message
			};
		}
		if (installState.Installed || runningInstaller)
		{
			return new RtssInstallerStatus
			{
				InstallationDetected = true,
				DetectionComplete = true,
				Message = runningInstaller ? "检测到 RTSS 安装器正在运行，请等待完成。" : "已检测到现有 RTSS，无需重复安装。"
			};
		}
		string path = Path.Combine(_root, "RTSS-7.3.7-verified.zip");
		bool flag2 = false;
		try
		{
			if (Directory.Exists(_root))
			{
				VerifyPathAncestors(_root, allowLeafMissing: false);
				VerifyNoLinks(_root);
				VerifyDirectoryAcl(new DirectoryInfo(_root));
			}
		}
		catch (Exception ex2) when (((ex2 is IOException || ex2 is UnauthorizedAccessException || ex2 is ArgumentException || ex2 is SecurityException) ? 1 : 0) != 0)
		{
			return new RtssInstallerStatus
			{
				DetectionComplete = false,
				Message = "RTSS 安装缓存权限无法确认，已禁用安装操作：" + ex2.Message
			};
		}
		try
		{
			FileAttributes? fileAttributes = ReadAttributesIfPresent(path);
			if (fileAttributes.HasValue)
			{
				FileAttributes valueOrDefault = fileAttributes.GetValueOrDefault();
				if ((valueOrDefault & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
				{
					throw new IOException("RTSS 安装包路径包含目录或重解析点。");
				}
				flag2 = VerifyPackage(path);
			}
		}
		catch (Exception ex3) when (((ex3 is IOException || ex3 is UnauthorizedAccessException || ex3 is ArgumentException || ex3 is SecurityException) ? 1 : 0) != 0)
		{
			return new RtssInstallerStatus
			{
				DetectionComplete = false,
				Message = "RTSS 安装包或缓存路径无法安全核验，已禁用安装操作：" + ex3.Message
			};
		}
		return new RtssInstallerStatus
		{
			DetectionComplete = true,
			PackageReady = flag2,
			RestartRequired = installState.RestartRequired,
			Message = installState.RestartRequired
				? "RTSS 未安装。" + (flag2 ? "安装包已校验。" : "可以先下载并校验安装包。") + RestartRequiredMessage
				: flag2 ? "RTSS 7.3.7 安装包已通过校验，可以静默安装。"
					: "RTSS 未安装。点击「静默安装 RTSS」可自动下载、校验并安装。"
		};
	}

	internal async Task<BackendResult> DownloadAsync(BackendCommandContext context)
	{
		try
		{
			if (!_isAdministrator())
			{
				return BackendResult.Failed("procman.rtss.installer.download", "RTSS 安装包存放目录受管理员保护；当前未启动下载。");
			}
			if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") != null)
			{
				return BackendResult.Failed("procman.rtss.installer.download", "隔离后端测试拒绝联网下载 RTSS 安装包。");
			}
			RtssInstallerStatus rtssInstallerStatus = ReadStatus();
			if (!rtssInstallerStatus.DetectionComplete)
			{
				return BackendResult.Failed("procman.rtss.installer.download", rtssInstallerStatus.Message);
			}
			if (rtssInstallerStatus.InstallationDetected)
			{
				return BackendResult.Failed("procman.rtss.installer.download", "已检测到 RTSS 安装，不需要下载；不会覆盖现有配置。");
			}
			using var operation = AcquireCacheLock();
			rtssInstallerStatus = ReadStatus();
			if (!rtssInstallerStatus.DetectionComplete || rtssInstallerStatus.InstallationDetected)
				return BackendResult.Failed(context.Command, rtssInstallerStatus.Message);
			await DownloadAndVerifyAsync(context.CancellationToken, context.Progress("rtss-installer-download"));
			var status = ReadStatus();
			return BackendResult.Ok("procman.rtss.installer.download", status.Message, status);
		}
		catch (OperationCanceledException)
		{
			return BackendResult.Cancelled("procman.rtss.installer.download", "RTSS 下载已取消；未启动安装器。完整下载文件保留，其余临时文件已清理。");
		}
		catch (Exception ex2)
		{
			return BackendResult.Failed("procman.rtss.installer.download", "RTSS 下载或校验失败：" + ex2.Message);
		}
	}

	internal async Task<BackendResult> InstallAsync(BackendCommandContext context)
	{
		const string command = BackendCommands.ProcmanRtssInstall;
		if (!_isAdministrator())
			return BackendResult.Failed(command, "RTSS 安装需要管理员权限。");
		if (Environment.GetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT") is not null)
			return BackendResult.Failed(command, "隔离后端测试拒绝下载、解包或启动 RTSS 安装器。");

		var launched = false;
		try
		{
			var token = context.CancellationToken;
			token.ThrowIfCancellationRequested();
			var status = ReadStatus();
			if (InstallBlockReason(status) is { } blocked)
				return BackendResult.Failed(command, blocked);

			using var operation = AcquireCacheLock();
			status = ReadStatus();
			if (InstallBlockReason(status) is { } blockedAfterLock)
				return BackendResult.Failed(command, blockedAfterLock);
			if (!status.PackageReady)
			{
				context.ReportProgress("正在从固定镜像下载 RTSS 安装包…", null, "rtss-installer-download");
				await DownloadAndVerifyAsync(token, context.Progress("rtss-installer-download"));
			}

			token.ThrowIfCancellationRequested();
			context.ReportProgress("正在复核 RTSS 安装包、安装器哈希和签名…", null, "rtss-installer-verify");
			var executable = ExtractAndVerifyInstaller();
			using var pin = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!VerifyExecutable(executable))
				throw new InvalidDataException("启动前 RTSS 安装器最终校验失败。");
			using var process = StartForCurrentLocation(executable, token);
			launched = true;
			context.ReportProgress("正在静默安装 RTSS，请等待…", null, "rtss-installer-run");
			using var observation = CancellationTokenSource.CreateLinkedTokenSource(token);
			observation.CancelAfter(TimeSpan.FromMinutes(4));
			await process.WaitForExitAsync(observation.Token);

			context.ReportProgress("安装器已退出，正在复查 RTSS…", null, "rtss-installer-recheck");
			using var recheck = RtssFrameLimiterService.AcquireLocationGate();
			return CheckSilentInstallExit(process.ExitCode, RtssInstallation.VerifyInstalledProgram);
		}
		catch (OperationCanceledException) when (launched)
		{
			return BackendResult.Failed(command, "等待 RTSS 安装结果超时或中断。安装器可能仍在运行，请稍后刷新状态。");
		}
		catch (OperationCanceledException)
		{
			return BackendResult.Cancelled(command, "RTSS 安装准备已取消，尚未启动安装器。");
		}
		catch (Exception ex)
		{
			return BackendResult.Failed(command, (launched ? "RTSS 安装结果复查失败：" : "RTSS 安装准备失败：") + ex.Message);
		}
	}

	private Process StartForCurrentLocation(string executable, CancellationToken token)
	{
		// Serialize the final check and process creation with a location change, not the network or wait.
		using var gate = RtssFrameLimiterService.AcquireLocationGate();
		if (InstallBlockReason(ReadStatus()) is { } blocked) throw new IOException(blocked);
		token.ThrowIfCancellationRequested();
		return _startInstaller(executable);
	}

	internal static BackendResult CheckSilentInstallExit(int exitCode, Func<RtssInstallation?> discover)
	{
		const string command = BackendCommands.ProcmanRtssInstall;
		if (exitCode != 0)
			return BackendResult.Failed(command, $"RTSS 安装器报告失败（退出码 {exitCode}），请刷新状态。");

		var installed = discover();
		if (installed is null)
			return BackendResult.Failed(command, "安装器已退出，但复查未找到可验证的 RTSS 主程序。");
		if (installed.FromManualSelection)
			return BackendResult.Failed(command, "安装期间 RTSS 位置已切换为手动选择；未将另一位置的主程序当作本次安装结果。请刷新核对。");
		if (installed.Version != ExpectedMainProgramVersion)
			return BackendResult.Failed(command, $"安装器已退出，但复查得到的 RTSS 主程序版本为 {installed.Version}，无法确认本次安装。");

		return BackendResult.Ok(command, "RTSS 7.3.7 已静默安装，并已复查主程序的版本与签名。");
	}

	private static string? InstallBlockReason(RtssInstallerStatus status)
	{
		if (!status.DetectionComplete || status.InstallationDetected) return status.Message;
		return status.RestartRequired ? RestartRequiredMessage : null;
	}

	private FileStream AcquireCacheLock()
	{
		EnsureSecureRoot();
		var path = Path.Combine(_root, "installer.lock");
		if ((ReadAttributesIfPresent(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) is { } attributes
			&& attributes != 0)
			throw new IOException("RTSS 安装锁路径不是普通文件。");
		try
		{
			return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
		}
		catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
		{
			throw new IOException("已有 RTSS 下载或安装任务，请等待完成后刷新状态。", ex);
		}
	}

	internal async Task DownloadAndVerifyAsync(CancellationToken token, IProgress<string>? progress = null)
	{
		token.ThrowIfCancellationRequested();
		EnsureSecureRoot();
		if (progress == null)
		{
			progress = new Progress<string>(_report);
		}
		string destination = Path.Combine(_root, "RTSS-7.3.7-verified.zip");
		if (File.Exists(destination) && VerifyPackage(destination))
		{
			progress.Report("RTSS 安装包已存在且 SHA-256 正确，复用已验证文件。");
			return;
		}
		if (File.Exists(destination))
		{
			VerifyNoLinks(destination);
			VerifyFileAcl(new FileInfo(destination));
			File.Delete(destination);
		}
		string temporary = Path.Combine(_root, ".rtss-download-" + Guid.NewGuid().ToString("N") + ".tmp");
		try
		{
			using HttpClient client = _createClient();
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, PackageUrl);
			using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
			HttpStatusCode statusCode = response.StatusCode;
			if (statusCode >= HttpStatusCode.MultipleChoices && statusCode < HttpStatusCode.BadRequest)
			{
				throw new IOException("下载站要求重定向，固定下载地址策略拒绝跟随或改换来源。");
			}
			response.EnsureSuccessStatusCode();
			if (!IsPinnedDownloadUri(response.RequestMessage?.RequestUri))
			{
				throw new IOException("RTSS 下载响应不属于固定 HTTPS 地址。");
			}
			long? contentLength = response.Content.Headers.ContentLength;
			if (contentLength.HasValue)
			{
				long valueOrDefault = contentLength.GetValueOrDefault();
				if (valueOrDefault != PackageSize)
				{
					throw new InvalidDataException("RTSS 下载声明大小与已审核文件不符。");
				}
			}
			ContentRangeHeaderValue contentRange = response.Content.Headers.ContentRange;
			if (contentRange != null && (contentRange.HasRange || contentRange.Length.GetValueOrDefault() != PackageSize))
			{
				throw new InvalidDataException("RTSS 下载响应为分段或大小不符内容，已拒绝。");
			}
			using (Stream input = await response.Content.ReadAsStreamAsync(token))
			{
				FileStream output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough | FileOptions.Asynchronous);
				try
				{
					byte[] buffer = new byte[81920];
					long total = 0L;
					int reported = -5;
					while (true)
					{
						int num = await input.ReadAsync(buffer, token);
						if (num == 0)
						{
							break;
						}
						total += num;
						if (total > PackageSize)
						{
							throw new InvalidDataException("RTSS 下载内容超过固定大小上限。");
						}
						await output.WriteAsync(buffer.AsMemory(0, num), token);
						int num2 = (int)(total * 100 / PackageSize);
						if (num2 >= reported + 5)
						{
							reported = num2;
							progress.Report($"下载 RTSS 7.3.7：{num2}%（{total:N0}/{PackageSize:N0} 字节）。");
						}
					}
					await output.FlushAsync(token);
					output.Flush(flushToDisk: true);
					if (total != PackageSize)
					{
						throw new InvalidDataException($"RTSS 下载大小不符（{total}/{PackageSize} 字节）。");
					}
				}
				finally
				{
					if (output != null)
					{
						await output.DisposeAsync();
					}
				}
			}
			if (!VerifyPackageHashAndSize(temporary))
			{
				throw new InvalidDataException("RTSS ZIP SHA-256 校验失败，拒绝保留。");
			}
			if (!VerifyPackageArchiveLayout(temporary))
			{
				throw new InvalidDataException("RTSS ZIP 内部文件清单异常，拒绝保留。");
			}
			ApplyProtectedFileAcl(temporary);
			token.ThrowIfCancellationRequested();
			File.Move(temporary, destination);
			VerifyNoLinks(destination);
			VerifyFileAcl(new FileInfo(destination));
			if (!VerifyPackageHashAndSize(destination))
			{
				throw new IOException("RTSS 安装包提交后校验不一致。");
			}
			progress.Report("RTSS 7.3.7 已下载，包大小、固定 SHA-256 与管理员保护权限均已复核。");
		}
		finally
		{
			try
			{
				if (File.Exists(temporary))
				{
					File.Delete(temporary);
				}
			}
			catch
			{
			}
		}
	}

	private string ExtractAndVerifyInstaller()
	{
		string text = Path.Combine(_root, "RTSS-7.3.7-verified.zip");
		if (!VerifyPackage(text))
		{
			throw new InvalidDataException("解包前 RTSS 安装包校验失败。");
		}
		if (!VerifyPackageArchiveLayout(text))
		{
			throw new InvalidDataException("RTSS ZIP 载荷清单与已核对的安装包不符。");
		}
		string text2 = Path.Combine(_root, "payload-7.3.7");
		string text3 = Path.Combine(text2, "RTSSSetup737.exe");
		VerifyPathAncestors(text2, allowLeafMissing: true);
		if (Directory.Exists(text2))
		{
			VerifyNoLinks(text2);
			VerifyDirectoryAcl(new DirectoryInfo(text2));
			if (!File.Exists(text3))
			{
				throw new IOException("RTSS 载荷目录存在非预期内容；未覆盖或清理该目录。");
			}
			VerifyNoLinks(text3);
			VerifyFileAcl(new FileInfo(text3));
			if (!VerifyExecutable(text3))
			{
				throw new IOException("已缓存的 RTSS 安装器未通过 SHA-256 或 Authenticode 核验；未覆盖该文件。");
			}
			return text3;
		}
		CreateProtectedDirectory(text2);
		try
		{
			using ZipArchive zipArchive = ZipFile.OpenRead(text);
			using (Stream stream = zipArchive.Entries.Single((ZipArchiveEntry e) => e.FullName == "RTSSSetup737.exe").Open())
			{
				using FileStream fileStream = new FileStream(text3, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough);
				stream.CopyTo(fileStream);
				fileStream.Flush(flushToDisk: true);
			}
			ApplyProtectedFileAcl(text3);
			VerifyFileAcl(new FileInfo(text3));
			if (!VerifyExecutable(text3))
			{
				throw new InvalidDataException("RTSS EXE 的固定 SHA-256、大小或 Authenticode 签名未通过核验。");
			}
			return text3;
		}
		catch
		{
			TryRemoveIncompletePayload(text2, text3);
			throw;
		}
	}

	internal bool VerifyPackageArchiveLayout(string path)
	{
		try
		{
			VerifyNoLinks(path);
			using ZipArchive zipArchive = ZipFile.OpenRead(path);
			return zipArchive.Entries.Count == 2 && zipArchive.Entries.Count((ZipArchiveEntry e) => e.FullName == "RTSSSetup737.exe" && e.Length == ExecutableSize && !e.FullName.Contains('/') && !e.FullName.Contains('\\')) == 1 && zipArchive.Entries.Count((ZipArchiveEntry e) => e.FullName == "downloaded_from_www.guru3d.com.txt" && !e.FullName.Contains('/') && !e.FullName.Contains('\\')) == 1;
		}
		catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is InvalidDataException) ? 1 : 0) != 0)
		{
			return false;
		}
	}

	private void TryRemoveIncompletePayload(string folder, string executable)
	{
		try
		{
			VerifyNoLinks(folder);
			VerifyDirectoryAcl(new DirectoryInfo(folder));
			if (File.Exists(executable))
			{
				VerifyNoLinks(executable);
				VerifyFileAcl(new FileInfo(executable));
				File.Delete(executable);
			}
			if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
			{
				Directory.Delete(folder);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("未验证的 RTSS 暂存载荷未清理，目录仍受保护：" + ex.Message);
		}
	}

	internal bool VerifyPackage(string path)
	{
		VerifyNoLinks(path);
		VerifyFileAcl(new FileInfo(path));
		return VerifyPackageHashAndSize(path);
	}

	internal bool VerifyPackageHashAndSize(string path)
	{
		try
		{
			VerifyNoLinks(path);
			using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			return fileStream.Length == PackageSize && Convert.ToHexString(SHA256.HashData(fileStream)) == PackageSha256;
		}
		catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) ? 1 : 0) != 0)
		{
			return false;
		}
	}

	internal bool VerifyExecutable(string path)
	{
		VerifyNoLinks(path);
		using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		if (fileStream.Length != ExecutableSize)
		{
			return false;
		}
		if (Convert.ToHexString(SHA256.HashData(fileStream)) != ExecutableSha256)
		{
			return false;
		}
		return _verifyTrust(path);
	}

	private void EnsureSecureRoot()
	{
		VerifyPathAncestors(_root, allowLeafMissing: true);
		if (!Directory.Exists(_root))
		{
			CreateProtectedDirectory(_root);
		}
		VerifyNoLinks(_root);
		VerifyDirectoryAcl(new DirectoryInfo(_root));
	}

	internal static bool IsPinnedDownloadUri(Uri? uri)
	{
		if ((object)uri != null && uri.IsAbsoluteUri)
		{
			return string.Equals(uri.AbsoluteUri, PackageUrl, StringComparison.Ordinal);
		}
		return false;
	}

	private static HttpClient CreateClient()
	{
		return new HttpClient(new SocketsHttpHandler
		{
			AllowAutoRedirect = false,
			ConnectTimeout = TimeSpan.FromSeconds(20.0)
		})
		{
			Timeout = Timeout.InfiniteTimeSpan
		};
	}

	private static Process StartSilent(string executable) =>
		Process.Start(SilentStartInfo(executable)) ?? throw new IOException("Windows 未能启动 RTSS 安装器。");

	internal static ProcessStartInfo SilentStartInfo(string executable)
	{
		var startInfo = new ProcessStartInfo(executable)
		{
			WorkingDirectory = Path.GetDirectoryName(executable),
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		startInfo.ArgumentList.Add("/S");
		return startInfo;
	}

	private static void CreateProtectedDirectory(string path)
	{
		DirectorySecurity directorySecurity = new DirectorySecurity();
		directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
		directorySecurity.SetOwner(new SecurityIdentifier("S-1-5-32-544"));
		string[] array = new string[2] { "S-1-5-18", "S-1-5-32-544" };
		foreach (string sddlForm in array)
		{
			directorySecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sddlForm), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
		}
		directorySecurity.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
		new DirectoryInfo(path).Create(directorySecurity);
		VerifyDirectoryAcl(new DirectoryInfo(path));
	}

	private static void ApplyProtectedFileAcl(string path)
	{
		FileInfo fileInfo = new FileInfo(path);
		FileSecurity accessControl = fileInfo.GetAccessControl();
		accessControl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
		accessControl.SetOwner(new SecurityIdentifier("S-1-5-32-544"));
		string[] array = new string[2] { "S-1-5-18", "S-1-5-32-544" };
		foreach (string sddlForm in array)
		{
			accessControl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sddlForm), FileSystemRights.FullControl, AccessControlType.Allow));
		}
		accessControl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
		fileInfo.SetAccessControl(accessControl);
		VerifyFileAcl(fileInfo);
	}

	private static void VerifyDirectoryAcl(DirectoryInfo directory)
	{
		VerifyAcl(directory.GetAccessControl(), isDirectory: true);
	}

	private static void VerifyFileAcl(FileInfo file)
	{
		VerifyAcl(file.GetAccessControl(), isDirectory: false);
	}

	internal static void VerifyAcl(FileSystemSecurity security, bool isDirectory)
	{
		RawSecurityDescriptor rawSecurityDescriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
		if (isDirectory && !rawSecurityDescriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected))
		{
			throw new IOException("RTSS 安装器缓存目录权限继承未关闭。");
		}
		string text = rawSecurityDescriptor.Owner?.Value;
		if ((text == "S-1-5-18" || text == "S-1-5-32-544") ? true : false)
		{
			RawAcl discretionaryAcl = rawSecurityDescriptor.DiscretionaryAcl;
			if (discretionaryAcl != null && rawSecurityDescriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) && rawSecurityDescriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected))
			{
				Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.Ordinal);
				AceEnumerator enumerator = discretionaryAcl.GetEnumerator();
				while (enumerator.MoveNext())
				{
					GenericAce current = enumerator.Current;
					CommonAce commonAce = current as CommonAce;
					bool flag = (object)commonAce == null || current.AceType != AceType.AccessAllowed;
					if (!flag)
					{
						bool flag2;
						switch (commonAce.SecurityIdentifier.Value)
						{
						case "S-1-5-18":
						case "S-1-5-32-544":
						case "S-1-5-32-545":
							flag2 = true;
							break;
						default:
							flag2 = false;
							break;
						}
						flag = !flag2;
					}
					if (flag)
					{
						throw new IOException("RTSS 安装器缓存包含未授权 ACL 项。");
					}
					dictionary.TryGetValue(commonAce.SecurityIdentifier.Value, out var value);
					dictionary[commonAce.SecurityIdentifier.Value] = value | commonAce.AccessMask;
				}
				const int fullControl = (int)FileSystemRights.FullControl;
				const int readAndExecute = (int)FileSystemRights.ReadAndExecute;
				// .NET adds Synchronize to allow rules; it does not grant write access.
				const int allowedUserAccess = readAndExecute | (int)FileSystemRights.Synchronize;
				if (!dictionary.TryGetValue("S-1-5-18", out var systemAccess) || (systemAccess & fullControl) != fullControl
					|| !dictionary.TryGetValue("S-1-5-32-544", out var adminAccess) || (adminAccess & fullControl) != fullControl
					|| !dictionary.TryGetValue("S-1-5-32-545", out var userAccess) || (userAccess & readAndExecute) == 0
					|| (userAccess & ~allowedUserAccess) != 0)
				{
					throw new IOException("RTSS 安装器缓存未限制为系统/管理员完全控制、Users 只读访问。");
				}
				return;
			}
		}
		throw new IOException("RTSS 安装器缓存权限或所有者未通过核验。");
	}

	private static void VerifyPathAncestors(string path, bool allowLeafMissing)
	{
		string fullPath = Path.GetFullPath(path);
		bool flag = allowLeafMissing;
		for (DirectoryInfo directoryInfo = new DirectoryInfo(fullPath); directoryInfo != null; directoryInfo = directoryInfo.Parent)
		{
			try
			{
				FileAttributes attributes = File.GetAttributes(directoryInfo.FullName);
				if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
				{
					throw new IOException("RTSS 安装器路径包含重解析点或非目录对象。");
				}
				flag = false;
			}
			catch (FileNotFoundException) when (flag)
			{
			}
			catch (DirectoryNotFoundException) when (flag)
			{
			}
		}
	}

	private static FileAttributes? ReadAttributesIfPresent(string path)
	{
		try
		{
			return File.GetAttributes(path);
		}
		catch (FileNotFoundException)
		{
			return null;
		}
		catch (DirectoryNotFoundException)
		{
			return null;
		}
	}

	private static void VerifyNoLinks(string path)
	{
		if (File.GetAttributes(Path.GetFullPath(path)).HasFlag(FileAttributes.ReparsePoint))
		{
			throw new IOException("RTSS 安装器路径包含重解析点。");
		}
	}

	private static bool IsAdministrator()
	{
		try
		{
			return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
		}
		catch
		{
			return false;
		}
	}

	private static bool VerifyAuthenticode(string path)
	{
		using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
		{
			TrustFile trustFile = default(TrustFile);
			trustFile.Size = (uint)Marshal.SizeOf<TrustFile>();
			trustFile.Path = path;
			TrustFile structure = trustFile;
			nint num = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
			try
			{
				Marshal.StructureToPtr(structure, num, fDeleteOld: false);
				TrustData trustData = default(TrustData);
				trustData.Size = (uint)Marshal.SizeOf<TrustData>();
				trustData.Ui = 2u;
				trustData.Choice = 1u;
				trustData.File = num;
				trustData.Flags = 4096u;
				TrustData data = trustData;
				Guid action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
				if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0)
				{
					return false;
				}
				using X509Certificate2 x509Certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
				return x509Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false).Equals(Publisher, StringComparison.OrdinalIgnoreCase);
			}
			finally
			{
				Marshal.DestroyStructure<TrustFile>(num);
				Marshal.FreeHGlobal(num);
			}
		}
	}

	[DllImport("wintrust.dll", ExactSpelling = true)]
	private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
}
