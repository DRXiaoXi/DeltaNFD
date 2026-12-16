using System;
using System.IO;
using System.IO.Compression;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Execution;
using DeltaNFD.Execution.Procman;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

internal static class RtssInstallerChecks
{
	internal static void RunReadOnlyDiscovery()
	{
		Environment.SetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT", null);
		var state = RtssInstallation.ReadInstallState();
		Console.WriteLine($"RTSS installer detection: installed={state.Installed}; restartRequired={state.RestartRequired}.");
		var installer = new RtssInstallerService(RtssInstallerService.DefaultRoot, isAdministrator: () => true);
		var status = installer.ReadStatus();
		Console.WriteLine($"RTSS cache read-only check: complete={status.DetectionComplete}; packageReady={status.PackageReady}; {status.Message}");
		var installation = RtssInstallation.Discover();
		Console.WriteLine(installation is null
			? "RTSS discovery returned no supported installation."
			: $"RTSS discovery succeeded: {installation.Directory} · {installation.Version} (read-only; no profile changes).");
	}
	internal static void Run()
	{
		string text = Path.Combine(Path.GetTempPath(), "RTSSInstallerChecks-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(text);
		int checkCount = 0;
		try
		{
			string text2 = Path.Combine(text, "rtss-installer");
			Directory.CreateDirectory(text2);
			string path = Path.Combine(text2, "bad.zip");
			File.WriteAllBytes(path, new byte[3] { 1, 2, 3 });
			RtssInstallerService rtssInstallerService = new RtssInstallerService(text2, () => (false, false), null, (string _) => true, null, null, () => true);
			Check(!rtssInstallerService.VerifyPackageHashAndSize(path), "reject wrong package size and hash");
			bool condition2 = false;
			try
			{
				rtssInstallerService.VerifyPackage(path);
			}
			catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException) ? 1 : 0) != 0)
			{
				condition2 = true;
			}
			Check(condition2, "reject installer files that do not have the protected cache ACL");
			var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
			var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
			var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
			foreach (var isDirectory in new[] { true, false })
			{
				FileSystemSecurity acl = isDirectory ? new DirectorySecurity() : new FileSecurity();
				acl.SetOwner(administrators);
				acl.SetAccessRuleProtection(true, false);
				acl.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
				acl.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
				acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
				RtssInstallerService.VerifyAcl(acl, isDirectory);
				Check(true, $"accept normal read/execute ACL with Synchronize (directory={isDirectory})");
				acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.WriteData, AccessControlType.Allow));
				bool rejected = false;
				try { RtssInstallerService.VerifyAcl(acl, isDirectory); }
				catch (IOException) { rejected = true; }
				Check(rejected, $"reject write access for ordinary Users (directory={isDirectory})");
			}
			Check(RtssInstallerService.PackageSize == 17998383L && RtssInstallerService.PackageSha256 == "9B084A8CB3E53EC1A673894D0B66E22B16C9FD8785636B020B2D422F3F2A820E", "package size and SHA-256 are pinned");
			Check(RtssInstallerService.ExecutableSize == 18078504L && RtssInstallerService.ExecutableSha256 == "04F4704CED86A68B650BF87156C02E69160E6C049B576661250250BEEABAA5EF", "nested executable size and SHA-256 are pinned");
			BackendReady backendReady = new BackendReady(Convert.ToBase64String(new byte[32]), "procman", "0.9500.0", 0, 1, 1L, Path.Combine(text, "backend.exe"), new string('a', 64));
			Check(BackendMessages.ParseReady(JsonSerializer.SerializeToElement(backendReady with
			{
				RtssInstallerVersion = 1
			}, BackendJson.SerializerOptions)).RtssInstallerVersion == 1, "ready handshake explicitly advertises RTSS installer support");
			Check(BackendMessages.ParseReady(JsonSerializer.SerializeToElement(backendReady, BackendJson.SerializerOptions)).RtssInstallerVersion == 0, "legacy backend defaults to unsupported RTSS installer capability");
			Check(BackendMessages.ParseReady(JsonSerializer.SerializeToElement(backendReady with
			{
				RtssInstallerVersion = 2
			}, BackendJson.SerializerOptions)).RtssInstallerVersion == 2, "ready advertises the silent RTSS installer");
			Check(RejectsReady(backendReady with { RtssInstallerVersion = 3 }), "unknown installer capability version is rejected");
			Check(RejectsReady(backendReady with { Module = "ace", RtssInstallerVersion = 1 }), "RTSS installer capability is limited to procman");
			Check(BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssDownload, 1)
				&& BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssDownload, 2), "download-only remains compatible");
			Check(BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssInstall, 2)
				&& !BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssInstall, 1),
				"a silent command never reaches a legacy interactive backend");
			Check(!BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssDownload, 0)
				&& !BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssInstall, 3), "unsupported backend refuses installer requests");
			Check(BackendClient.SupportsRtssInstaller(BackendCommands.ProcmanRtssStatus, 0), "legacy backend retains RTSS status read capability");
			string[] supportedRoots = { @"C:\Program Files (x86)", @"C:\Program Files" };
			Check(RtssInstallation.IsSupportedInstallDirectory(@"C:\Program Files (x86)\RivaTuner Statistics Server", supportedRoots), "accept registered RTSS directory under x86 Program Files");
			Check(RtssInstallation.IsSupportedInstallDirectory(@"C:\Program Files\RivaTuner Statistics Server", supportedRoots), "accept registered RTSS directory under native Program Files");
			Check(!RtssInstallation.IsSupportedInstallDirectory(@"C:\Program Files (x86)", supportedRoots), "reject Program Files root itself");
			Check(!RtssInstallation.IsSupportedInstallDirectory(@"C:\Program Files (x86)evil\RivaTuner Statistics Server", supportedRoots), "reject similarly prefixed sibling directory");
			Check(!RtssInstallation.IsSupportedInstallDirectory(@"D:\Apps\RivaTuner Statistics Server", supportedRoots), "reject installation outside Program Files");
			Check(RtssInstallerService.IsPinnedDownloadUri(new Uri(RtssInstallerService.PackageUrl))
                && !RtssInstallerService.IsPinnedDownloadUri(new Uri("https://example.com/rtss.zip")),
                "package source accepts only the exact fixed HTTPS mirror URI");
			string fixturePrograms = Path.Combine(text, "Program Files (x86)");
			string fixtureRtss = Path.Combine(fixturePrograms, "RivaTuner Statistics Server");
			string fixtureExe = Path.Combine(fixtureRtss, "RTSS.exe");
			Directory.CreateDirectory(Path.Combine(fixtureRtss, "Profiles"));
			File.WriteAllText(Path.Combine(fixtureRtss, "RTSSHooks64.dll"), "uninstall residue");
			var registeredDirectories = RtssInstallation.GetInstallDirectories([fixturePrograms], [(fixtureRtss + "\\", null)]);
			Check(registeredDirectories.SequenceEqual([fixtureRtss]) && !registeredDirectories.Any(RtssInstallation.HasMainExecutable),
				"InstallDir and preserved profile or DLL without RTSS.exe are not an installation");
			var legacyDirectories = RtssInstallation.GetInstallDirectories([fixturePrograms], [(null, fixtureExe), (fixtureRtss, null)]);
			Check(legacyDirectories.SequenceEqual([fixtureRtss]), "legacy InstallPath and InstallDir resolve to one candidate");
			Check(RtssInstallation.HasPendingFileOperation(registeredDirectories, [@"*1\??\" + Path.Combine(fixtureRtss, "RTSSHooks64.dll"), ""]),
				"Windows pending RTSS cleanup is recognized");
			Check(!RtssInstallation.HasPendingFileOperation(registeredDirectories, [@"\??\" + fixtureRtss + "-backup\\RTSSHooks64.dll", ""]),
				"pending cleanup outside the RTSS directory does not block installation");
			File.WriteAllText(fixtureExe, "presence fixture, never launched");
			Check(registeredDirectories.Any(RtssInstallation.HasMainExecutable), "an existing executable still blocks duplicate installation");
			string text3 = Path.Combine(text2, "traversal.zip");
			using (ZipArchive zipArchive = ZipFile.Open(text3, ZipArchiveMode.Create))
			{
				using StreamWriter streamWriter = new StreamWriter(zipArchive.CreateEntry("../RTSSSetup737.exe").Open());
				streamWriter.Write("not the RTSS installer");
			}
			string text4 = Path.Combine(text2, "source.zip");
			using (ZipArchive zipArchive2 = ZipFile.Open(text4, ZipArchiveMode.Create))
			{
				using (StreamWriter streamWriter2 = new StreamWriter(zipArchive2.CreateEntry("RTSSSetup737.exe").Open()))
				{
					streamWriter2.Write("not the RTSS installer");
				}
				using StreamWriter streamWriter3 = new StreamWriter(zipArchive2.CreateEntry("unexpected.txt").Open());
				streamWriter3.Write("unexpected");
			}
			Check(!rtssInstallerService.VerifyPackageHashAndSize(text3) && !rtssInstallerService.VerifyPackageHashAndSize(text4), "reject wrong package hashes and sizes");
			Check(!rtssInstallerService.VerifyPackageArchiveLayout(text3) && !rtssInstallerService.VerifyPackageArchiveLayout(text4), "reject traversal and unexpected archive layouts before extraction");
			string path2 = Path.Combine(text2, "corrupt.zip");
			File.WriteAllBytes(path2, new byte[8] { 80, 75, 5, 6, 0, 0, 0, 0 });
			Check(!rtssInstallerService.VerifyPackageArchiveLayout(path2), "reject corrupt archive data before extraction");
			var setup = Path.Combine(text, "RTSSSetup737.exe");
			var startInfo = RtssInstallerService.SilentStartInfo(setup);
			Check(startInfo.FileName == setup && startInfo.WorkingDirectory == text
				&& !startInfo.UseShellExecute && startInfo.CreateNoWindow && startInfo.ArgumentList.SequenceEqual(["/S"]),
				"native NSIS setup gets exactly the case-sensitive silent switch without a shell");
			var installedBuild = new RtssInstallation(text, "7.3.5.28314");
			Check(RtssInstallerService.CheckSilentInstallExit(0, () => installedBuild).Status == BackendResultStatuses.Ok,
				"success requires exit zero and the build carried by the pinned 7.3.7 package");
			Check(RtssInstallerService.CheckSilentInstallExit(0, () => null).Status == BackendResultStatuses.Failed,
				"exit zero alone does not prove installation");
			Check(RtssInstallerService.CheckSilentInstallExit(0, () => installedBuild with { Version = "7.3.5.1" }).Status
				== BackendResultStatuses.Failed, "unexpected RTSS build is not reported as successful");
			Check(RtssInstallerService.CheckSilentInstallExit(2, () => throw new InvalidOperationException("unexpected recheck")).Message
				.Contains("退出码 2", StringComparison.Ordinal), "nonzero installer exit is reported as failure");
			Check(!File.Exists(setup), "test validation never extracts or launches payloads");
			Environment.SetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT", null);
			try
			{
				Check(!new RtssInstallerService(Path.Combine(text, "unknown"), delegate
				{
					throw new IOException("fixture");
				}, null, null, null, null, () => true).ReadStatus().DetectionComplete, "unknown installation state fails closed");
				RtssInstallerStatus rtssInstallerStatus = new RtssInstallerService(Path.Combine(text, "installed"), () => (true, false), null, null, null, null, () => true, () => false).ReadStatus();
				Check((object)rtssInstallerStatus != null && rtssInstallerStatus.DetectionComplete && rtssInstallerStatus.InstallationDetected && !rtssInstallerStatus.PackageReady, "existing RTSS is preserved and blocks install actions");
				var badCache = new RtssInstallerService(text2, () => (false, false),
					createClient: () => throw new InvalidOperationException("download must not start"),
					isAdministrator: () => true, installerRunning: () => false);
				var download = new BackendCommandContext(BackendCommands.ProcmanRtssDownload, default, Guid.NewGuid(), Guid.NewGuid(),
					CancellationToken.None, _ => { });
				var failure = badCache.DownloadAsync(download).GetAwaiter().GetResult();
				Check(failure.Status == "failed" && failure.Message.Contains("缓存权限", StringComparison.Ordinal),
					"the download precheck reports the actual cache permission failure");
				var pending = new RtssInstallerService(Path.Combine(text, "pending-restart"), () => (false, true),
					isAdministrator: () => true, installerRunning: () => false);
				var pendingStatus = pending.ReadStatus();
				Check(pendingStatus.DetectionComplete && !pendingStatus.InstallationDetected && pendingStatus.RestartRequired
					&& pendingStatus.Message.Contains("可以先下载", StringComparison.Ordinal), "RTSS pending restart is uninstalled and can download");
				var request = new BackendCommandContext(BackendCommands.ProcmanRtssInstall, default, Guid.NewGuid(), Guid.NewGuid(),
					CancellationToken.None, _ => { });
				var blocked = pending.InstallAsync(request).GetAwaiter().GetResult();
				Check(blocked.Status == "failed" && blocked.Message.Contains("请重启", StringComparison.Ordinal),
					"backend refuses to launch until Windows completes the pending cleanup");
				var removed = new RtssInstallerService(Path.Combine(text, "removed"), () => (false, false),
					isAdministrator: () => true, installerRunning: () => false).ReadStatus();
				Check(removed.DetectionComplete && !removed.InstallationDetected && !removed.RestartRequired,
					"RTSS remains uninstalled and follows the normal installer flow once cleanup finishes");
				var wizard = new RtssInstallerService(Path.Combine(text, "running-wizard"), () => (false, false),
					isAdministrator: () => true, installerRunning: () => true).ReadStatus();
				Check(wizard.DetectionComplete && wizard.InstallationDetected, "an existing wizard still blocks duplicate launch");
			}
			finally
			{
				Environment.SetEnvironmentVariable("DELTANFD_BACKEND_ISOLATED_ROOT", text);
			}
			Console.WriteLine($"RTSS installer contract and hash checks: {checkCount} passed; no download, installation, or process launch.");
		}
		finally
		{
			try
			{
				Directory.Delete(text, recursive: true);
			}
			catch
			{
			}
		}
		static bool RejectsReady(BackendReady ready)
		{
			try { BackendMessages.ParseReady(JsonSerializer.SerializeToElement(ready, BackendJson.SerializerOptions)); return false; }
			catch (BackendContractException) { return true; }
		}

		void Check(bool condition, string label)
		{
			if (!condition)
			{
				throw new InvalidOperationException("RTSS installer check failed: " + label);
			}
			checkCount++;
		}
	}
}
