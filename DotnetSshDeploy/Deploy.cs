using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Renci.SshNet;
using SshNet.Agent;

namespace DotnetSshDeploy
{
	internal class Deploy
	{
		#region Private data

		private const string EncryptedPasswordPrefix = "$$crypt$$";

		/// <summary>The time to wait for an SSH agent. A running agent responds immediately.</summary>
		private static readonly TimeSpan agentTimeout = TimeSpan.FromSeconds(1);

		private bool quietMode;
		private bool hideProgressMode;
		private bool verboseMode;
		private bool encryptPasswordMode;
		private bool singleThread;
		private string configFileName = "";
		private string? profileName;
		private ConfigFile? configFile;
		private Profile? activeProfile;
		private ConnectionInfo? connectionInfo;
		private readonly List<FileEntry> localFiles = [];
		private readonly List<FileEntry> remoteFiles = [];
		private List<FileEntry> localOnlyFiles = [];
		private List<FileEntry> remoteOnlyFiles = [];
		private List<FileEntry> localModifiedFiles = [];
		private List<FileEntry> filesToUpload = [];
		private readonly List<string> filesToDelete = [];
		private string tempUploadDirectory = "";
		private bool profileChanged;

		#endregion Private data

		#region Execution wrapper

		public int Execute(string[] args)
		{
			try
			{
				return ExecuteInternal(args);
			}
			catch (AppException ex)
			{
				Console.Error.WriteLine(ex.Message);
				return 1;
			}
			catch (Exception ex)
			{
				if (verboseMode)
				{
					Console.Error.WriteLine($"Error: An unhandled exception has occurred: {ex}");
				}
				else
				{
					Console.Error.WriteLine($"Error: An unhandled exception has occurred: {ex.Message}");
				}
				return 1;
			}
			finally
			{
#if DEBUG
				if (System.Diagnostics.Debugger.IsAttached)
				{
					Console.WriteLine("Press any key to exit...");
					Console.ReadKey(true);
				}
#endif
			}
		}

		#endregion Execution wrapper

		public int ExecuteInternal(string[] args)
		{
			var startTime = DateTime.UtcNow;

			ReadArgs(args);
			FindConfigFile();
			ReadConfigFile();
			LoadProfile();
			if (activeProfile == null)
				throw new AppException("No profile specified and no default or single profile available.");
			if (encryptPasswordMode)
				return HandleEncryptPassword();
			if (!quietMode)
				ConsoleOutput($"Deploying to {activeProfile.UserName}@{activeProfile.HostName}:{activeProfile.RemotePath}");

			InitializeConnectionInfo();
			if (connectionInfo == null)
				throw new AppException("No connectionInfo set.");   // Should never happen here
			FindLocalFiles();

			using (var sshClient = new SshClient(connectionInfo))
			using (var sftpClient = new SftpClient(connectionInfo))
			{
				Connect(sftpClient);
				ChangeRemoteDirectory(sftpClient);
				FindRemoteFiles(sftpClient);
				if (!HandleNewRemoteOnlyFiles())
					return 2;
				if (profileChanged && !SaveProfile())
					Console.Error.WriteLine("Warning: Profile data will be unchanged at next deployment.");
				if (filesToUpload.Count == 0 && filesToDelete.Count == 0)
				{
					if (!quietMode)
						ConsoleOutput("Remote already up-to-date.");
					return 0;
				}

				RunSshCommands(sshClient, "pre-upload", activeProfile.Commands?.PreUpload);
				UploadFiles(sftpClient);
				RunSshCommands(sshClient, "pre-install", activeProfile.Commands?.PreInstall);
				DeleteFiles(sftpClient);
				CopyUploadedFiles(sshClient);
				RunSshCommands(sshClient, "post-install", activeProfile.Commands?.PostInstall);
			}
			if (!quietMode)
				ConsoleOutput($"Finished in {(DateTime.UtcNow - startTime).TotalSeconds:N2}s.");
			return 0;
		}

		#region Argument handling methods

		private void ReadArgs(string[] args)
		{
			bool optionMode = true;
			Action<string>? nextArgHandler = null;   // NOTE: This can only handle a single next argument at a time

			foreach (string arg in args)
			{
				if (nextArgHandler != null)
				{
					nextArgHandler(arg);
					nextArgHandler = null;
				}
				else if (arg == "--")
				{
					optionMode = false;
				}
				else if (optionMode && arg.StartsWith('-'))
				{
					switch (arg[1..])
					{
						case "c":
							nextArgHandler = x => configFileName = x;
							break;
						case "e":
							encryptPasswordMode = true;
							break;
						case "p":
							hideProgressMode = true;
							break;
						case "q":
							quietMode = true;
							break;
						case "s":
							singleThread = true;
							break;
						case "v":
							verboseMode = true;
							break;
						default:
							throw new AppException($"Invalid option: {arg}");
					}
				}
				else if (profileName == null)
				{
					profileName = arg;
				}
				else
				{
					throw new AppException($"Too many arguments: {arg}");
				}
			}
			if (nextArgHandler != null)
			{
				throw new AppException("Missing value after last argument.");
			}

			if (verboseMode) quietMode = false;   // Verbose overrides quiet
		}

		#endregion Argument handling methods

		#region Configuration file methods

		private void FindConfigFile()
		{
			if (!string.IsNullOrWhiteSpace(configFileName))
			{
				configFileName = Environment.ExpandEnvironmentVariables(configFileName);
				if (!File.Exists(configFileName))
				{
					throw new AppException($"Specified config file not found: {configFileName}");
				}
			}
			else
			{
				string testFileName;
				if (File.Exists(testFileName = "sshDeploy.json"))
				{
					configFileName = testFileName;
				}
				else if (File.Exists(testFileName = Path.Combine("Properties", "sshDeploy.json")))
				{
					configFileName = testFileName;
				}
				else
				{
					throw new AppException("No config file found.");
				}
			}
			if (verboseMode)
				ConsoleOutput($"- Using config file: {configFileName}");
		}

		private void ReadConfigFile()
		{
			string json;
			try
			{
				json = File.ReadAllText(configFileName);
			}
			catch (Exception ex)
			{
				throw new AppException($"Error reading config file: {ex.Message}", ex);
			}

			try
			{
				configFile = JsonSerializer.Deserialize(json, JsonContext.Config.ConfigFile);
			}
			catch (Exception ex)
			{
				throw new AppException($"Error parsing config file: {ex.Message}", ex);
			}
			if (configFile?.Profiles == null)
			{
				throw new AppException($"No profiles defined in config file: {configFileName}");
			}
		}

		private void LoadProfile()
		{
			if (string.IsNullOrWhiteSpace(profileName))
			{
				profileName = configFile!.Profiles.FirstOrDefault(kvp => kvp.Value.IsDefault).Key;
			}
			if (string.IsNullOrWhiteSpace(profileName) && configFile!.Profiles.Count == 1)
			{
				profileName = configFile!.Profiles.Keys.First();
			}
			if (string.IsNullOrWhiteSpace(profileName))
			{
				throw new AppException("No profile specified and no default or single profile available.");
			}

			if (!configFile!.Profiles.TryGetValue(profileName, out activeProfile))
			{
				throw new AppException($"Profile \"{profileName}\" is not defined in config file: {configFileName}");
			}
			if (string.IsNullOrWhiteSpace(activeProfile.HostName))
			{
				throw new AppException($"No hostName specified in profile \"{profileName}\".");
			}
			if (string.IsNullOrWhiteSpace(activeProfile.UserName))
			{
				throw new AppException($"No userName specified in profile \"{profileName}\".");
			}
		}

		private bool SaveProfile(bool throwOnError = false)
		{
			if (verboseMode)
				ConsoleOutput("- Saving config file due to changes");

			// Serialize JSON data
			string json;
			try
			{
				json = JsonSerializer.Serialize(configFile!, JsonContext.Config.ConfigFile);
				json = json.TrimEnd() + Environment.NewLine;
			}
			catch (Exception ex)
			{
				if (throwOnError)
					throw new AppException($"Error serializing config file: {ex.Message}", ex);
				Console.Error.WriteLine($"Error serializing config file: {ex.Message}");
				return false;
			}

			// Create backup of existing file
			try
			{
				File.Copy(configFileName, configFileName + ".bak", true);
			}
			catch (Exception ex)
			{
				if (throwOnError)
					throw new AppException($"Error backing up config file: {ex.Message}", ex);
				Console.Error.WriteLine($"Error backing up config file: {ex.Message}");
				return false;
			}

			// Write new config file
			try
			{
				File.WriteAllText(configFileName, json);
			}
			catch (Exception ex)
			{
				if (throwOnError)
					throw new AppException($"Error writing config file (backup created): {ex.Message}", ex);
				Console.Error.WriteLine($"Error writing config file (backup created): {ex.Message}");
				return false;
			}

			// Delete backup file
			try
			{
				File.Delete(configFileName + ".bak");
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Error deleting backup config file: {ex.Message}");
				// Don't return false
			}
			return true;
		}

		private int HandleEncryptPassword()
		{
			if (!OperatingSystem.IsWindows())
				throw new AppException("Encrypted passwords are only supported on Windows.");

			Console.Write("Password [" + (!string.IsNullOrEmpty(activeProfile!.Password) ? "****" : "") + "] (space to delete): ");
			string input = ReadLineMasked();
			Console.WriteLine();
			if (input == " ")
				activeProfile.Password = null;
			else if (input != "")
				activeProfile.Password = EncryptedPasswordPrefix + CryptoHelper.EncryptWindows(input);
			else
				return 0;   // Keep unchanged
			SaveProfile(throwOnError: true);
			return 0;
		}

		private static string ReadLineMasked()
		{
			string input = "";
			while (true)
			{
				var keyInfo = Console.ReadKey(true);
				if (keyInfo.Key == ConsoleKey.Enter)
				{
					break;
				}
				else if (keyInfo.Key == ConsoleKey.Backspace)
				{
					if (input.Length > 0)
					{
						input = input[..^1];
						Console.Write("\b \b");
					}
				}
				else if (keyInfo.KeyChar != 0)
				{
					input += keyInfo.KeyChar;
					Console.Write("*");
				}
			}
			return input;
		}

		#endregion Configuration file methods

		#region Connection methods

		private void InitializeConnectionInfo()
		{
			int port = activeProfile!.Port != 0 ? activeProfile.Port : 22;
			var authMethods = new List<AuthenticationMethod>();
			if (!string.IsNullOrWhiteSpace(activeProfile.Password))
			{
				string password = activeProfile.Password;
				if (password.StartsWith(EncryptedPasswordPrefix, StringComparison.Ordinal))
				{
					if (!OperatingSystem.IsWindows())
						throw new AppException("Encrypted passwords are only supported on Windows.");
					try
					{
						password = CryptoHelper.DecryptWindows(password[EncryptedPasswordPrefix.Length..]);
					}
					catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
					{
						throw new AppException($"Error decrypting the password, maybe it was encrypted by another user or on another computer: {ex.Message}", ex);
					}
				}
				authMethods.Add(new PasswordAuthenticationMethod(activeProfile.UserName, password));
			}
			if (!string.IsNullOrWhiteSpace(activeProfile.KeyFileName))
			{
				string keyFileName = GetAbsolutePath(activeProfile.KeyFileName);
				if (!string.IsNullOrWhiteSpace(keyFileName))
				{
					try
					{
						PrivateKeyFile key;
						if (!string.IsNullOrWhiteSpace(activeProfile.KeyFilePassphrase))
						{
							key = new PrivateKeyFile(keyFileName, activeProfile.KeyFilePassphrase);
						}
						else
						{
							key = new PrivateKeyFile(keyFileName);
						}
						authMethods.Add(new PrivateKeyAuthenticationMethod(activeProfile.UserName, key));
					}
					catch (InvalidOperationException ex)
					{
						throw new AppException($"Error loading the private key, maybe the passphrase is wrong: {ex.Message}", ex);
					}
					catch (Exception ex)
					{
						throw new AppException($"Error loading the private key: {ex.Message}", ex);
					}
				}
			}

			if (string.IsNullOrWhiteSpace(activeProfile.Password) &&
				string.IsNullOrWhiteSpace(activeProfile.KeyFileName))
			{
				var keys = GetAgentKeys("SSH agent", () => new SshAgent(agentTimeout));
				if (OperatingSystem.IsWindows())
				{
					keys.AddRange(GetAgentKeys("Pageant", () => new Pageant()));
				}
				// Both agents may provide the same keys. Servers count each one as a login attempt.
				keys = [.. keys.DistinctBy(GetPublicKeyId)];

				if (keys.Count == 0)
					throw new AppException("No password or key file specified and found no keys in a running SSH agent.");
				authMethods.Add(new PrivateKeyAuthenticationMethod(activeProfile.UserName, [.. keys]));
			}

			connectionInfo = new ConnectionInfo(activeProfile.HostName!, port, activeProfile.UserName!, [.. authMethods]);
		}

		/// <summary>
		/// Gets all keys from an SSH agent. An agent that is not running is skipped.
		/// </summary>
		private List<IPrivateKeySource> GetAgentKeys(string name, Func<SshAgent> createAgent)
		{
			try
			{
				var keys = createAgent().RequestIdentities();
				if (verboseMode)
					ConsoleOutput($"- Found {keys.Length} keys in {name}");
				return [.. keys];
			}
			catch (Exception ex)
			{
				if (verboseMode)
					ConsoleOutput($"- Skipping {name}, not available: {ex.Message}");
				return [];
			}
		}

		private static string GetPublicKeyId(IPrivateKeySource key) =>
			Convert.ToBase64String(key.HostKeyAlgorithms.First().Data);

		private void Connect(BaseClient client)
		{
			int retry = 10;
			while (retry-- > 0)
			{
				try
				{
					client.Connect();
					if (verboseMode)
						ConsoleOutput($"- {client.GetType().Name} connected");
					return;
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine($"Error connecting to server (retrying): {ex.Message}");
					Thread.Sleep(2000);
				}
			}
			throw new AppException("Giving up connecting to server.");
		}

		#endregion Connection methods

		#region File scanning methods

		private bool IsIgnoredLocalFile(string fileName) =>
			IsIgnoredFile(fileName, activeProfile?.IgnoredLocalFiles ?? []);

		private bool IsIgnoredRemoteFile(string fileName) =>
			IsIgnoredFile(fileName, activeProfile?.IgnoredRemoteFiles ?? []);

		private static bool IsIgnoredFile(string fileName, IEnumerable<string> ignoredList)
		{
			if (ignoredList != null)
			{
				foreach (string ignored in ignoredList)
				{
					string regex = "^" + Regex.Escape(ignored).Replace(@"\*\*", ".*").Replace(@"\*", @"[^/\\]*").Replace(@"\?", ".") + "$";
					if (Regex.IsMatch(fileName, regex)) return true;
				}
			}
			return false;
		}

		private string GetAbsolutePath(string path)
		{
			path = path
				.Replace('\\', Path.DirectorySeparatorChar)
				.Replace('/', Path.DirectorySeparatorChar);
			path = Environment.ExpandEnvironmentVariables(path);
			if (!Path.IsPathRooted(path))
			{
				string configFileDir = Path.GetDirectoryName(Path.GetFullPath(configFileName)) ?? "";
				path = Path.Combine(configFileDir, path);
			}
			return path;
		}

		private void FindLocalFiles(string relativePath = "")
		{
			try
			{
				string path = Path.Combine(GetAbsolutePath(activeProfile!.LocalPath ?? ""), relativePath);

				foreach (string file in Directory.GetDirectories(path))
				{
					string relativeFile = (relativePath + "/" + Path.GetFileName(file)).TrimStart('/');
					if (IsIgnoredLocalFile(relativeFile + "/"))
						continue;

					localFiles.Add(new FileEntry { Name = relativeFile + "/" });
					FindLocalFiles(relativeFile);
				}
				foreach (string file in Directory.GetFiles(path))
				{
					string relativeFile = (relativePath + "/" + Path.GetFileName(file)).TrimStart('/');
					if (IsIgnoredLocalFile(relativeFile))
						continue;

					var fi = new FileInfo(file);
					localFiles.Add(new FileEntry { Name = relativeFile, UtcTime = fi.LastWriteTimeUtc, Length = fi.Length });
				}
			}
			catch (Exception ex) when (ex is not AppException)
			{
				throw new AppException($"Error scanning local files: {ex.Message}", ex);
			}
		}

		private void ChangeRemoteDirectory(SftpClient sftpClient)
		{
			try
			{
				sftpClient.ChangeDirectory(activeProfile!.RemotePath ?? "");
			}
			catch (Exception ex)
			{
				throw new AppException($"Error changing to remote directory: {ex.Message}", ex);
			}
		}

		private void FindRemoteFiles(SftpClient client, string relativePath = "")
		{
			if (verboseMode)
			{
				ConsoleOutput($"- {Environment.CurrentManagedThreadId,2}> Scanning remote path: {relativePath}");
			}
			try
			{
				var tasks = new List<Task>();
				string path = client.WorkingDirectory + "/" + relativePath;
				foreach (var file in client.ListDirectory(path).ToList())
				{
					if (file.Name == "." || file.Name == "..") continue;

					string relativeFile = (relativePath + "/" + file.Name).TrimStart('/');

					if (file.IsDirectory)
					{
						lock (remoteFiles)
						{
							remoteFiles.Add(new FileEntry { Name = relativeFile + "/" });
						}
						if (singleThread)
							FindRemoteFiles(client, relativeFile);
						else
							tasks.Add(Task.Run(() => FindRemoteFiles(client, relativeFile)));
					}
					else
					{
						lock (remoteFiles)
						{
							remoteFiles.Add(new FileEntry { Name = relativeFile, UtcTime = file.LastWriteTimeUtc, Length = file.Length });
						}
					}
				}
				tasks.ForEach(task => task.GetAwaiter().GetResult());
			}
			catch (Exception ex) when (ex is not AppException)
			{
				throw new AppException($"Error scanning remote files: {ex.Message}", ex);
			}

			if (relativePath == "")
			{
				localFiles.Sort((a, b) => a.Name.CompareTo(b.Name));
				remoteFiles.Sort((a, b) => a.Name.CompareTo(b.Name));

				localOnlyFiles = [.. localFiles.Where(lf => !remoteFiles.Any(rf => rf.Name == lf.Name))];
				remoteOnlyFiles = [.. remoteFiles.Where(rf => !localFiles.Any(lf => lf.Name == rf.Name))];
				localModifiedFiles = [.. localFiles
					.Where(lf =>
						lf.Length != remoteFiles.FirstOrDefault(rf => rf.Name == lf.Name)?.Length ||
						Math.Abs((lf.UtcTime - (remoteFiles.FirstOrDefault(rf => rf.Name == lf.Name)?.UtcTime ?? DateTime.MinValue)).TotalSeconds) > 2)];
				filesToUpload = [.. localOnlyFiles, .. localModifiedFiles];
				if (verboseMode)
				{
					ConsoleOutput($"- {localOnlyFiles.Count} local-only, {remoteOnlyFiles.Count} remote-only, {localModifiedFiles.Count} locally modified files");
					ConsoleOutput($"- {filesToUpload.Count} files to upload");
				}
			}
		}

		private bool HandleNewRemoteOnlyFiles()
		{
			foreach (var file in remoteOnlyFiles.Where(f => !IsIgnoredRemoteFile(f.Name)))
			{
				bool isInDirectoryToDelete = filesToDelete.Any(f => f.EndsWith('/') && file.Name.StartsWith(f));
				if (isInDirectoryToDelete)
				{
					filesToDelete.Add(file.Name);
					continue;
				}

				int subdirFilesCount = -1;
				if (file.Name.EndsWith('/'))
				{
					subdirFilesCount = remoteOnlyFiles.Count(f => f.Name.Length > file.Name.Length && f.Name.StartsWith(file.Name));
				}
				if (!HandleNewRemoteOnlyFile(file, subdirFilesCount)) return false;
			}
			if (verboseMode)
			{
				var remoteIgnoredFiles = remoteOnlyFiles
					.Where(f => IsIgnoredRemoteFile(f.Name))
					.ToList();
				if (remoteIgnoredFiles.Count != 0)
				{
					ConsoleOutput("- Current remote-only ignored files:");
					foreach (var remoteIgnoredFile in remoteIgnoredFiles)
					{
						if (remoteIgnoredFile.Name.EndsWith('/'))
							ConsoleOutput($"  - {remoteIgnoredFile.Name}");
						else
							ConsoleOutput($"  - {remoteIgnoredFile.Name} ({remoteIgnoredFile.Length:N0} bytes)");
					}
				}
				ConsoleOutput($"- {filesToDelete.Count} files to delete");
			}
			return true;
		}

		private bool HandleNewRemoteOnlyFile(FileEntry file, int subdirFilesCount)
		{
			if (subdirFilesCount < 0)
				ConsoleOutput($"File only exists in remote: {file.Name}");
			else
				ConsoleOutput($"Directory with {subdirFilesCount} entries only exists in remote: {file.Name}");
			while (true)
			{
				Console.Write("(D)elete, (k)eep once, keep (a)lways, (c)ancel?");
				var key = Console.ReadKey(true);
				switch (key.Key)
				{
					case ConsoleKey.D:
						Console.WriteLine(" d");
						filesToDelete.Add(file.Name);
						break;
					case ConsoleKey.K:
						Console.WriteLine(" k");
						break;
					case ConsoleKey.A:
						Console.WriteLine(" a");
						if (activeProfile!.IgnoredRemoteFiles == null)
							activeProfile.IgnoredRemoteFiles = [];
						activeProfile.IgnoredRemoteFiles.Add(file.Name);
						profileChanged = true;
						break;
					case ConsoleKey.C:
					case ConsoleKey.Escape:
						Console.WriteLine(" c");
						return false;
					default:
						Console.WriteLine();
						continue;
				}
				break;
			}
			return true;
		}

		#endregion File scanning methods

		#region File transfer methods

		private DateTime uploadStartTime;
		private long uploadedBytes;
		private long uploadTotalBytes;

		private void UploadFiles(SftpClient sftpClient)
		{
			if (filesToUpload.Count == 0) return;   // Nothing to do

			tempUploadDirectory = "__upload" + (DateTime.UtcNow.Ticks / 10000);   // Milliseconds
			uploadTotalBytes = filesToUpload.Sum(f => f.Length);
			if (!quietMode)
			{
				ConsoleOutput($"Uploading {filesToUpload.Count} files ({FormatByteCount(uploadTotalBytes)}) to {tempUploadDirectory}");
			}
			var createdDirectories = new HashSet<string>();
			string localPath = GetAbsolutePath(activeProfile!.LocalPath ?? "");
			uploadStartTime = DateTime.UtcNow;
			var progressCts = new CancellationTokenSource();
			var progressTask = Task.Run(() => ShowUploadProgress(progressCts.Token));
			try
			{
				var tasks = new List<Task>();
				foreach (var file in filesToUpload)
				{
					try
					{
						CreateDirectoryForFile(sftpClient, file, createdDirectories);
						if (!file.Name.EndsWith('/'))
						{
							if (singleThread)
							{
								UploadFile(sftpClient, file, localPath);
							}
							else
							{
								// Make sure there are not more than 5 active upload tasks
								while (tasks.Count > 5)
								{
									tasks.Remove(Task.WhenAny(tasks).GetAwaiter().GetResult());
								}

								tasks.Add(Task.Run(() =>
								{
									try
									{
										UploadFile(sftpClient, file, localPath);
									}
									catch (Exception ex)
									{
										throw new AppException($"Error uploading file \"{file.Name}\": {ex.Message}", ex);
									}
								}));
							}
						}
					}
					catch (Exception ex) when (ex is not AppException)
					{
						throw new AppException($"Error uploading file \"{file.Name}\": {ex.Message}", ex);
					}
				}
				Task.WhenAll(tasks).GetAwaiter().GetResult();
			}
			finally
			{
				progressCts.Cancel();
				progressTask.GetAwaiter().GetResult();
			}
		}

		private void CreateDirectoryForFile(SftpClient sftpClient, FileEntry file, HashSet<string> createdDirectories)
		{
			string remoteFile = tempUploadDirectory + "/" + file.Name;
			string[] segments = remoteFile.Split('/');
			for (int i = 1; i < segments.Length; i++)
			{
				string path = string.Join("/", segments.Take(i));
				if (!createdDirectories.Contains(path))
				{
					if (verboseMode)
					{
						lock (this)
						{
							ConsoleOutput($"- Creating remote directory {path}");
						}
					}
					sftpClient.CreateDirectory(path);
					createdDirectories.Add(path);
				}
			}
		}

		private void UploadFile(SftpClient sftpClient, FileEntry file, string localPath)
		{
			if (verboseMode)
			{
				lock (this)
				{
					ConsoleOutput($"- {Environment.CurrentManagedThreadId,2}> Uploading file {file.Name} ({file.Length:N0} bytes)");
				}
			}
			long lastProgress = 0;
			using (var stream = File.OpenRead(Path.Combine(localPath, file.Name)))
			{
				sftpClient.UploadFile(stream, tempUploadDirectory + "/" + file.Name, offset =>
				{
					lock (this)
					{
						uploadedBytes -= lastProgress;
						uploadedBytes += lastProgress = (long)offset;
					}
				});
			}
			var sftpFile = sftpClient.Get(tempUploadDirectory + "/" + file.Name);
			sftpFile.LastWriteTimeUtc = file.UtcTime;
			sftpFile.UpdateStatus();
			lock (this)
			{
				uploadedBytes -= lastProgress;
				uploadedBytes += file.Length;
			}
		}

		private async Task ShowUploadProgress(CancellationToken cancellationToken)
		{
			if (quietMode || hideProgressMode)
				return;

			while (!cancellationToken.IsCancellationRequested)
			{
				lock (this)
				{
					// Start computing time after 2% of uploaded data, at least 1 byte
					if (uploadedBytes > 0 && uploadTotalBytes > 0 && uploadedBytes > uploadTotalBytes / 50)
					{
						DateTime now = DateTime.UtcNow;
						int percent = (int)Math.Round(uploadedBytes * 100.0 / uploadTotalBytes);
						double elapsedSeconds = (now - uploadStartTime).TotalSeconds;
						double totalSeconds = (double)elapsedSeconds / uploadedBytes * uploadTotalBytes;
						double remainingSeconds = totalSeconds - elapsedSeconds;
						string remainingStr;
						if (remainingSeconds > 60)
							remainingStr = $"{remainingSeconds / 60:N0} minutes remaining";
						else
							remainingStr = $"{remainingSeconds:N0} seconds remaining";
						ConsoleOutputProgress($"{percent}% - {FormatByteCount(uploadedBytes)}/{FormatByteCount(uploadTotalBytes)} - {remainingStr}");
					}
				}
				try
				{
					await Task.Delay(1000, cancellationToken);
				}
				catch (OperationCanceledException)
				{
					break;
				}
			}

			// Clear last progress output
			ClearCurrentLine();
		}

		private void DeleteFiles(SftpClient sftpClient)
		{
			if (filesToDelete.Count == 0) return;   // Nothing to do

			if (!quietMode)
				ConsoleOutput($"Deleting {filesToDelete.Count} files ({filesToDelete.Sum(f => f.Length)} bytes)");
			// Group by directory depth, delete deepest level first, then their parent directories
			foreach (var sameDepthGroup in filesToDelete.GroupBy(f => GetPathDirectoryDepth(f)).OrderByDescending(g => g.Key))
			{
				// Wait for completion after each depth level
				var tasks = new List<Task>();
				foreach (string file in sameDepthGroup)
				{
					try
					{
						if (verboseMode)
						{
							if (file.EndsWith('/'))
								ConsoleOutput($"- Deleting directory {file}");
							else
								ConsoleOutput($"- Deleting file {file} ({file.Length:N0} bytes)");
						}

						if (singleThread)
						{
							sftpClient.Delete(file);
						}
						else
						{
							// Make sure there are not more than 10 active delete tasks
							while (tasks.Count > 10)
							{
								tasks.Remove(Task.WhenAny(tasks).GetAwaiter().GetResult());
							}

							tasks.Add(Task.Run(() =>
							{
								try
								{
									sftpClient.Delete(file);
								}
								catch (Exception ex)
								{
									throw new AppException($"Error deleting file \"{file}\": {ex.Message}", ex);
								}
							}));
						}
					}
					catch (Exception ex) when (ex is not AppException)
					{
						throw new AppException($"Error deleting file \"{file}\": {ex.Message}", ex);
					}
				}
				Task.WhenAll(tasks).GetAwaiter().GetResult();
			}
		}

		private static int GetPathDirectoryDepth(string path)
		{
			int directoryDepth = path.Count(c => c == '/');
			if (path.EndsWith('/'))
				directoryDepth--;
			return directoryDepth;
		}

		private void CopyUploadedFiles(SshClient sshClient)
		{
			if (filesToUpload.Count != 0)
			{
				string commandText = $"cp -prvT \"{activeProfile!.RemotePath}/{tempUploadDirectory}\" \"{activeProfile.RemotePath}\"";
				if (!RunSshCommands(sshClient, "copy", [commandText], throwOnError: false, showName: false))
					throw new AppException("New files could not be copied.");
				commandText = $"rm -r \"{activeProfile.RemotePath}/{tempUploadDirectory}\"";
				if (!RunSshCommands(sshClient, "delete", [commandText], throwOnError: false, showName: false))
					Console.Error.WriteLine("Uploaded temporary files could not be deleted.");
			}
		}

		#endregion File transfer methods

		#region Command execution methods

		private bool RunSshCommands(SshClient client, string name, IEnumerable<string>? commands, bool throwOnError = true, bool showName = true)
		{
			if (commands?.Any() != true) return true;   // Nothing to do

			string capitalisedName = name.Length > 1 ? string.Concat(name[..1].ToUpper(), name.AsSpan(1)) : name.ToUpper();
			if (!client.IsConnected)
				Connect(client);
			if (!quietMode && showName || verboseMode)
				ConsoleOutput($"Running {name} commands");

			foreach (string commandText in commands)
			{
				try
				{
					if (verboseMode)
						ConsoleOutput("$ " + commandText);
					var command = client.RunCommand(commandText);
					if (command.ExitStatus == null || command.ExitStatus != 0 || verboseMode)
					{
						Console.Error.Write(command.Result);
						Console.Error.Write(command.Error);
					}
					if (command.ExitStatus == null || command.ExitStatus != 0)
					{
						if (throwOnError)
							throw new AppException($"{capitalisedName} command failed: {commandText}");
						Console.Error.WriteLine($"{capitalisedName} command failed: {commandText}");
						return false;
					}
				}
				catch (Exception ex)
				{
					if (throwOnError)
						throw new AppException($"Error executing {name} command: {commandText}\n  {ex.Message}", ex);
					Console.Error.WriteLine($"Error executing {name} command: {commandText}\n  {ex.Message}", ex);
					return false;
				}
			}
			return true;
		}

		#endregion Command execution methods

		#region Output methods

		private bool isProgressOnCurrentLine;

		private static string FormatByteCount(long length)
		{
			if (length < 1024)
				return length + " bytes";
			if (length < 10 * 1024)
				return Math.Round(length / 1024.0, 1) + " KiB";
			if (length < 1024 * 1024)
				return Math.Round(length / 1024.0) + " KiB";
			if (length < 10 * 1024 * 1024)
				return Math.Round(length / 1024.0 / 1024.0, 1) + " MiB";
			return Math.Round(length / 1024.0 / 1024.0) + " MiB";
		}

		private void ConsoleOutput(string line)
		{
			lock (this)
			{
				if (isProgressOnCurrentLine)
				{
					ClearCurrentLine();
				}
				Console.WriteLine(line);
			}
		}

		private void ConsoleOutputProgress(string line)
		{
			lock (this)
			{
				if (isProgressOnCurrentLine)
				{
					ClearCurrentLine();
				}
				Console.Write(line);
				isProgressOnCurrentLine = true;
			}
		}

		private void ClearCurrentLine()
		{
			lock (this)
			{
				int length = Console.CursorLeft;
				if (length > 0)
				{
					Console.CursorLeft = 0;
					Console.Write(new string(' ', length));
					Console.CursorLeft = 0;
				}
				isProgressOnCurrentLine = false;
			}
		}

		#endregion Output methods
	}

	#region Configuration file data structures

	public class ConfigFile
	{
		public Dictionary<string, Profile> Profiles { get; set; } = [];
	}

	public class Profile
	{
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public bool IsDefault { get; set; }
		public string? HostName { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public int Port { get; set; }
		public string? UserName { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public string? Password { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public string? KeyFileName { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public string? KeyFilePassphrase { get; set; }
		public string? LocalPath { get; set; }
		public string? RemotePath { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public List<string>? IgnoredLocalFiles { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public List<string>? IgnoredRemoteFiles { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public ProfileCommands? Commands { get; set; }
	}

	public class ProfileCommands
	{
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public List<string>? PreUpload { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public List<string>? PreInstall { get; set; }
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
		public List<string>? PostInstall { get; set; }
	}

	[JsonSerializable(typeof(ConfigFile))]
	internal partial class JsonContext : JsonSerializerContext
	{
		/// <summary>
		/// Gets the context for config files. Use this instead of <see cref="Default"/>, which knows
		/// nothing about these options. Reading is as tolerant as in previous versions.
		/// </summary>
		public static JsonContext Config { get; } = new(new JsonSerializerOptions
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			PropertyNameCaseInsensitive = true,
			NumberHandling = JsonNumberHandling.AllowReadingFromString,
			ReadCommentHandling = JsonCommentHandling.Skip,
			AllowTrailingCommas = true,
			WriteIndented = true,
			// Keep non-ASCII characters readable, the file is never embedded in HTML
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
		});
	}

	#endregion Configuration file data structures

	#region File data structure

	internal class FileEntry
	{
		public required string Name { get; set; }
		public DateTime UtcTime { get; set; }
		public long Length { get; set; }
	}

	#endregion File data structure

	#region Application error handling

	internal class AppException : ApplicationException
	{
		public AppException(string message)
			: base(message)
		{
		}

		public AppException(string message, Exception innerException)
			: base(message, innerException)
		{
		}
	}

	#endregion Application error handling
}
