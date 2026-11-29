using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Discord;
using Discord.Net;
using Discord.Rest;
using Discord.WebSocket;
using Valkyrja.entities;
using guid = System.UInt64;

namespace Valkyrja.service
{
	public class SkywinderClient
	{
		private Monitoring Monitoring;

		internal DiscordSocketClient Client = new DiscordSocketClient();
		private readonly Config Config = Config.Load();
		private readonly Regex RegexCommandParams = new Regex("\"[^\"]+\"|\\S+", RegexOptions.Compiled);
		private CancellationTokenSource MainUpdateCancel;
		private Task MainUpdateTask;

		private DateTime LastShardCleanupTime = DateTime.UtcNow;

		DateTime FrameTimeOld = DateTime.UtcNow;
		private string ProcNetOld = "";
		private string ProcDiskOld = "";
		private string RootRaidSync = "-1";
		private string RootRaidFailedDrives = "-1";
		private string DataRaidSync = "-1";
		private string DataRaidFailedDrives = "-1";
		private string NvmeRaidSync = "-1";
		private string NvmeRaidFailedDrives = "-1";
		private bool ShuttingDown = false;
		public bool IsValkOnline = true;
		private int RestartCounter = 0;

		public SkywinderClient()
		{
			SetEvents();
		}

		~SkywinderClient()
		{
			this.Monitoring.Dispose();
		}

		public async Task Connect()
		{
			await this.Client.LoginAsync(TokenType.Bot, this.Config.BotToken).ConfigureAwait(false);
			await this.Client.StartAsync().ConfigureAwait(false);

			if( this.MainUpdateTask == null )
			{
				this.MainUpdateCancel = new CancellationTokenSource();
				this.MainUpdateTask = Task.Factory.StartNew(MainUpdate, this.MainUpdateCancel.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
			}

			if( this.Monitoring == null )
				this.Monitoring = new Monitoring(this.Config);
		}

//Update
		private async Task MainUpdate()
		{
			while( !this.MainUpdateCancel.IsCancellationRequested )
			{
				DateTime frameTime = DateTime.UtcNow;
				TimeSpan deltaTime = frameTime - this.FrameTimeOld;
				this.FrameTimeOld = frameTime;

				try
				{
					StringBuilder shards = new StringBuilder();
					GlobalContext dbContext = GlobalContext.Create(this.Config.GetDbConnectionString());
					foreach( Shard shard in dbContext.Shards )
					{
						shards.AppendLine(shard.GetShortStatsString());
					}

					this.IsValkOnline = dbContext.Shards.All(s => s.TimeStarted > DateTime.MinValue);

					if( DateTime.UtcNow - this.LastShardCleanupTime > TimeSpan.FromMinutes(3) )
					{
						this.LastShardCleanupTime = DateTime.UtcNow;
						foreach( Shard shard in dbContext.Shards )
						{
							shard.TimeStarted = DateTime.MinValue;
							shard.IsConnecting = false;
						}

						dbContext.SaveChanges();

						string json = Bash.Run("lvs --reportformat json -o lv_name,copy_percent,vg_missing_pv_count");

						var lvs = new Dictionary<string, JsonElement>();
						using (var doc = JsonDocument.Parse(json))
						{
							foreach (var report in doc.RootElement.GetProperty("report").EnumerateArray())
							foreach (var lv in report.GetProperty("lv").EnumerateArray())
								lvs.TryAdd(lv.GetProperty("lv_name").GetString()!, lv.Clone());
						}

						(string Sync, string Failed) Status(string name) =>
							lvs.TryGetValue(name, out var lv)
								? (lv.GetProperty("copy_percent").GetString() ?? "",
									 lv.GetProperty("vg_missing_pv_count").GetString() ?? "")
								: ("-1", "-1");

						(this.RootRaidSync, this.RootRaidFailedDrives) = Status("root");
						(this.DataRaidSync, this.DataRaidFailedDrives) = Status("raid5");
						(this.NvmeRaidSync, this.NvmeRaidFailedDrives) = Status("nvmeraid5lv");
						this.Monitoring.RootRaidSync.Set(double.Parse(this.RootRaidSync));
						this.Monitoring.RootRaidFailedDrives.Set(double.Parse(this.RootRaidFailedDrives));
						this.Monitoring.DataRaidSync.Set(double.Parse(this.DataRaidSync));
						this.Monitoring.DataRaidFailedDrives.Set(double.Parse(this.DataRaidFailedDrives));
						this.Monitoring.NvmeRaidSync.Set(double.Parse(this.NvmeRaidSync));
						this.Monitoring.NvmeRaidFailedDrives.Set(double.Parse(this.NvmeRaidFailedDrives));
					}

					dbContext.Dispose();

					double cpuUtil = 0; //%
					double gpuUtil = 0; //%
					double memUsed = 0; //GB
					double vramUsed = 0;
					double diskUtil = 0; //MB/s
					double netUtil = 0; //Mbps
					double cpuTemp = 0;
					double gpuTemp = 0;
					double latencyCloudflare = 0;
					double latencyGoogle = 0; //Not-a-google-anymore
					double latencyDiscord = 0;
					//long latencyVmF1 = 0;
					//long latencyVmR1 = 0;

					try
					{
						string cpuUtilString = Bash.Run("{ head -1 /proc/stat; sleep 1; head -1 /proc/stat; } | awk '{i=$5; t=0; for(k=2;k<=9;k++) t+=$k} NR==1{i0=i;t0=t} NR==2{printf \"%.1f\", 100*(1-(i-i0)/(t-t0))}'");
						cpuUtil = double.Parse(cpuUtilString); //%

						string procMem = Bash.Run("cat /proc/meminfo | grep MemAvailable | grep -oP '\\d+'");
						memUsed =  128.0 - double.Parse(procMem) / 1048576; //GB

						string procDiskCurrent = Bash.Run("cat /proc/diskstats | grep -P '(sd[abcdef]|nvme)'");
						diskUtil = GetDiskMBps(this.ProcDiskOld, procDiskCurrent, deltaTime.TotalSeconds); //Mbps
						this.ProcDiskOld = procDiskCurrent;

						string procNetCurrent = Bash.Run("cat /proc/net/dev | grep eth1");
						netUtil = GetNetMbps(this.ProcNetOld, procNetCurrent, deltaTime.TotalSeconds); //Mbps
						this.ProcNetOld = procNetCurrent;

						string cpuTempString = Bash.Run("sensors | grep -e 'Tctl' | awk '{print $2}' | grep -oP '\\d\\d'");
						if( !string.IsNullOrEmpty(cpuTempString) )
							cpuTemp = double.Parse(cpuTempString);

						string gpuTempString = Bash.Run("nvidia-smi | grep -oP '\\d\\dC' | grep -oP '\\d\\d'");
						if( !string.IsNullOrEmpty(gpuTempString) )
							gpuTemp = double.Parse(gpuTempString);
						string gpuUtilString = Bash.Run("nvidia-smi | grep -oP '\\d+(?=%)'");
						if( !string.IsNullOrEmpty(gpuUtilString) )
							gpuUtil = double.Parse(gpuUtilString);
						string vramUsedString = Bash.Run("nvidia-smi | grep -oP '\\d+(?=MiB\\s*/)'");
						if( !string.IsNullOrEmpty(vramUsedString) )
							vramUsed = double.Parse(vramUsedString);

						latencyCloudflare = this.PingMs("1.1.1.1");
						latencyGoogle = this.PingMs("4.2.2.4");
						latencyDiscord = this.PingMs("gateway.discord.gg");
						//latencyVmF1 = (await pingReplyVmF1).RoundtripTime;
						//latencyVmR1 = (await pingReplyVmR1).RoundtripTime;
					}
					catch( Exception exception )
					{
						LogException(exception, "--Update: Monitoring data");
					}

					this.Monitoring.CpuUtil.Set(cpuUtil);
					this.Monitoring.GpuUtil.Set(gpuUtil);
					this.Monitoring.MemUsed.Set(memUsed);
					this.Monitoring.DiskUtil.Set(diskUtil);
					this.Monitoring.NetUtil.Set(netUtil);
					this.Monitoring.VramUsed.Set(vramUsed);
					this.Monitoring.CpuTemp.Set(cpuTemp);
					this.Monitoring.GpuTemp.Set(gpuTemp);

					this.Monitoring.LatencyCloudflare.Set(latencyCloudflare);
					this.Monitoring.LatencyGoogle.Set(latencyGoogle); //Not-a-google-anymore
					this.Monitoring.LatencyDiscord.Set(latencyDiscord);
					//this.Monitoring.VmFedora1.Set(latencyVmF1);
					//this.Monitoring.VmRhel1.Set(latencyVmR1);

					if( this.Client == null ||
					    this.Client.ConnectionState != ConnectionState.Connected ||
					    this.Client.LoginState != LoginState.LoggedIn )
					{
						await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, (TimeSpan.FromSeconds(1f / this.Config.TargetFps) - (DateTime.UtcNow - frameTime)).TotalMilliseconds)));
						continue;
					}

					string message = null;
					if( this.ShuttingDown )
						message = "Server Status: <https://status.valkyrja.app>\n" +
						          $"```md\n[        Last update ][ {Utils.GetTimestamp(DateTime.UtcNow)} ]\n" +
						          $"[              State ][ Down for Maintenance    ]```\n" +
						          $"<:offwinder:438702031155494912>";
					else
						message = "Server Status: <https://status.valkyrja.app>\n" +
						          $"```md\n[         Last update ][ {Utils.GetTimestamp(DateTime.UtcNow)} ]\n" +
						          $"[        Memory usage ][ {memUsed / 128.0f * 100:#00.00} % ({memUsed:000.00}/128 GB) ]\n" +
						          $"[     CPU utilization ][ {(cpuUtil):#00.00} %                 ]\n" +
								      $"[       CPU Tctl Temp ][ +{cpuTemp:#00.0}°C                 ]\n" +
								      $"[          Tesla Temp ][ +{gpuTemp:#00.0}°C                 ]\n" +
						          $"[          Tesla VRAM ][ {vramUsed / 16384.0f * 100:#00.00}% ({vramUsed/1024.0f:#00.00}/16GB)     ]\n" +
						          $"[    Disk utilization ][ {diskUtil:#000.00} MB/s             ]\n" +
						          $"[ Network utilization ][ {netUtil:#000.00} Mbps             ]\n" +
						          $"[  CF Network latency ][ {latencyCloudflare:#0} ms                  {(latencyCloudflare < 10 ? "  " : latencyCloudflare < 100 ? " " : "")}]\n" +
						          $"[      Root Raid Sync ][ {double.Parse(this.RootRaidSync):000.00} %                ]\n" +
						          $"[  Root Raid Failures ][ {int.Parse(this.RootRaidFailedDrives):0}                       ]\n" +
						          $"[      Data Raid Sync ][ {double.Parse(this.DataRaidSync):000.00} %                ]\n" +
						          $"[  Data Raid Failures ][ {int.Parse(this.DataRaidFailedDrives):0}                       ]\n" +
						          $"[      NVMe Raid Sync ][ {double.Parse(this.NvmeRaidSync):000.00} %                ]\n" +
						          $"[  NVMe Raid Failures ][ {int.Parse(this.NvmeRaidFailedDrives):0}                       ]\n" +
						          $"```\n";

					foreach( Config.Server server in this.Config.Servers )
					{
						try
						{
							//Update
							SocketGuild guild;
							SocketTextChannel statusChannel;
							RestUserMessage statusMessage;
							if( (guild = this.Client.GetGuild(server.GuildId)) != null &&
							    (statusChannel = guild.GetTextChannel(server.StatusChannelId)) != null )
							{
								try
								{
									if( this.Config.CreateNewMessages && server.StatusMessageId == 0 || (statusMessage = (RestUserMessage)await statusChannel.GetMessageAsync(server.StatusMessageId)) == null )
									{
										statusMessage = await statusChannel.SendMessageAsync("Loading status service...");
										this.Config.Servers.First(s => s.GuildId == server.GuildId).StatusMessageId = statusMessage.Id;
										this.Config.Save();
										continue;
									}

									string modifiedMessage = message;
									if( !this.ShuttingDown && this.Config.PrintShardsOnGuildId == server.GuildId )
									{
										modifiedMessage += shards.ToString();
									}

									await statusMessage.ModifyAsync(m => m.Content = modifiedMessage);
								}
								catch( HttpException exception )
								{
									this.Monitoring.Error500s.Inc();
									LogException(exception, "--Update: server loop - 500");
								}
							}
						}
						catch( Exception exception )
						{
							LogException(exception, "--Update: server loop");
						}
					}
				}
				catch( Exception exception )
				{
					LogException(exception, "Main Update");
				}

				await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, (TimeSpan.FromSeconds(1f / this.Config.TargetFps) - (DateTime.UtcNow - frameTime)).TotalMilliseconds)));
			}
		}

public static double GetDiskMBps(string procDiskOld, string procDiskCurrent, double deltaTime)
{
	if (deltaTime <= 0)
		return 0;

	var lineSep = new[] { '\n', '\r' };
	var fieldSep = new[] { ' ', '\t' };

	var oldSectors = new Dictionary<string, ulong>();
	foreach (var line in procDiskOld.Split(lineSep, StringSplitOptions.RemoveEmptyEntries))
	{
		var f = line.Split(fieldSep, StringSplitOptions.RemoveEmptyEntries);
		if (f.Length >= 10)
			oldSectors[f[2]] = ulong.Parse(f[5]) + ulong.Parse(f[9]);
	}

	ulong deltaSectors = 0;
	foreach (var line in procDiskCurrent.Split(lineSep, StringSplitOptions.RemoveEmptyEntries))
	{
		var f = line.Split(fieldSep, StringSplitOptions.RemoveEmptyEntries);
		if (f.Length < 10)
			continue;

		ulong current = ulong.Parse(f[5]) + ulong.Parse(f[9]);
		ulong old;
		if (oldSectors.TryGetValue(f[2], out old) && current >= old)
			deltaSectors += current - old; // skip devices that are new or were reset
	}

	return deltaSectors * 512.0 / 1e6 / deltaTime; // diskstats sectors are always 512 bytes
}

public static double GetNetMbps(string procNetOld, string procNetCurrent, double deltaTime)
{
	if (deltaTime <= 0)
		return 0;

	Func<string, ulong> totalBytes = text =>
	{
		int colon = text.IndexOf(':');
		if (colon < 0)
			return 0;

		var f = text.Substring(colon + 1).Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
		return f.Length >= 9 ? ulong.Parse(f[0]) + ulong.Parse(f[8]) : 0; // rx bytes + tx bytes
	};

	ulong oldBytes = totalBytes(procNetOld);
	ulong currentBytes = totalBytes(procNetCurrent);
	if (currentBytes < oldBytes)
		return 0;

	return (currentBytes - oldBytes) * 8.0 / 1e6 / deltaTime;
}

		private double PingMs(string host)
		{
			string output = Bash.Run($"LC_ALL=C ping -n -c 1 -W 1 {host}");
			Match m = Regex.Match(output ?? "", @"time=([\d.]+)");
			return m.Success ? double.Parse(m.Groups[1].Value) : 0f;
		}

		private void GetCommandAndParams(string message, out string command, out string trimmedMessage, out string[] parameters)
		{
			string input = message.Substring(this.Config.Prefix.Length);
			trimmedMessage = "";
			parameters = null;

			MatchCollection regexMatches = this.RegexCommandParams.Matches(input);
			if( regexMatches.Count == 0 )
			{
				command = input.Trim();
				return;
			}

			command = regexMatches[0].Value;

			if( regexMatches.Count > 1 )
			{
				trimmedMessage = input.Substring(regexMatches[1].Index).Trim('\"', ' ', '\n');
				Match[] matches = new Match[regexMatches.Count];
				regexMatches.CopyTo(matches, 0);
				parameters = matches.Skip(1).Select(p => p.Value).ToArray();
				for(int i = 0; i < parameters.Length; i++)
					parameters[i] = parameters[i].Trim('"');
			}
		}

		private async Task ClientDisconnected(Exception exception)
		{
			this.Monitoring.Disconnects.Inc();
			if( exception.Message == "Server requested a reconnect" ||
			    exception.Message == "Server missed last heartbeat" )
				Console.WriteLine($"Discord Client died:\n{  exception.Message}");
			else
			{
				Console.WriteLine($"Discord Client died:\n{  exception.Message}\nRestarting.");
				await Restart();
			}
		}

		private async Task Restart()
		{
			if( ++this.RestartCounter > 30 )
			{
				Environment.Exit(0);
				return;
			}

			await Task.Delay(TimeSpan.FromMinutes(1));
			Console.WriteLine($"Disposing of the Discord client");
			//this.Client.Dispose(); //Locks up.
			this.Client = null;
			await Task.Delay(TimeSpan.FromMinutes(1));
			Console.WriteLine($"Reconnecting...");
			this.Client = new DiscordSocketClient();
			SetEvents();
			await Connect();
		}

		private void SetEvents()
		{
			this.Client.MessageReceived += ClientOnMessageReceived;
			this.Client.MessageUpdated += ClientOnMessageUpdated;
			this.Client.Disconnected += ClientDisconnected;
		}

		private async Task ClientOnMessageUpdated(Cacheable<IMessage, ulong> cacheable, SocketMessage socketMessage, ISocketMessageChannel arg3)
		{
			await ClientOnMessageReceived(socketMessage);
		}

		private async Task ClientOnMessageReceived(SocketMessage socketMessage)
		{
			try
			{
				await HandleCommands(socketMessage);
			}
			catch( Exception e )
			{
				LogException(e, socketMessage.Author.Username + socketMessage.Author.Discriminator + ": " + socketMessage.Content);
			}
		}

		private async Task HandleCommands(SocketMessage socketMessage)
		{
			if( socketMessage.Content == null ||
			    string.IsNullOrWhiteSpace(this.Config.Prefix) ||
			    !socketMessage.Content.StartsWith(this.Config.Prefix) )
				return;

			string response = "", commandString = "", trimmedMessage = "";
			string[] parameters;
			if( !string.IsNullOrWhiteSpace(this.Config.Prefix) && socketMessage.Content.StartsWith(this.Config.Prefix) )
				GetCommandAndParams(socketMessage.Content, out commandString, out trimmedMessage, out parameters);

			try
			{
				if( this.Config.AdminIDs2.Contains(socketMessage.Author.Id) && commandString == "serviceRestart" )
				{
					if( string.IsNullOrWhiteSpace(trimmedMessage) || !this.Config.ServiceNames2.Contains(trimmedMessage + ".service") )
					{
						response = "Invalid parameter - service name";
					}
					else
					{
						Console.WriteLine("Executing !serviceRestart " + trimmedMessage + " | " + socketMessage.Author.Id + " | " + socketMessage.Author.Username);
						response = "Restart successful: `" + await Systemd.RestartService(trimmedMessage + ".service") + "`";
					}
				}
				else
				{

					if( !this.Config.AdminIDs.Contains(socketMessage.Author.Id) )
						return;

					switch( commandString ) //TODO: Replace by Valk's command handling...
					{
						case "serviceStatus":
							if( string.IsNullOrWhiteSpace(trimmedMessage) || !this.Config.ServiceNames.Contains(trimmedMessage + ".service") )
							{
								response = "Invalid parameter - service name";
								break;
							}

							Console.WriteLine("Executing !serviceStatus " + trimmedMessage + " | " + socketMessage.Author.Id + " | " + socketMessage.Author.Username);
							response = await Systemd.GetServiceStatus(trimmedMessage + ".service");
							break;
						case "serviceRestart":
							if( string.IsNullOrWhiteSpace(trimmedMessage) || !this.Config.ServiceNames.Contains(trimmedMessage + ".service") )
							{
								response = "Invalid parameter - service name";
								break;
							}

							Console.WriteLine("Executing !serviceRestart " + trimmedMessage + " | " + socketMessage.Author.Id + " | " + socketMessage.Author.Username);
							response = "Restart successful: `" + await Systemd.RestartService(trimmedMessage + ".service") + "`";
							break;
						case "maintenance":
						case "shutdown":
						case "poweroff":
							this.ShuttingDown = true;
							response = "State: `Down for Maintenance`";
							break;
						case "endMaintenance":
							this.ShuttingDown = false;
							response = "State: `Online`";
							break;
						default:
							return;
					}
				}
			}
			catch( Exception e )
			{
				response = "Systemd haz spit out an error: \n  " + e.Message;
				LogException(e, socketMessage.Author.Username + socketMessage.Author.Discriminator + ": " + socketMessage.Content);
			}

			if( !string.IsNullOrWhiteSpace(response) )
				await socketMessage.Channel.SendMessageAsync(response);
		}

		public string GetPrefix(guid serverId)
		{
			GlobalContext dbContext = GlobalContext.Create(this.Config.GetDbConnectionString());
			string prefix = dbContext.ServerConfigurations.FirstOrDefault(c => c.ServerId == serverId)?.CommandPrefix ?? this.Config.Prefix;
			dbContext.Dispose();
			return prefix;
		}

		public void LogException(Exception e, string data = "")
		{
			Console.WriteLine("Exception: " + e.Message);

			if( string.IsNullOrWhiteSpace(data) )
				Console.WriteLine("Data: " + data);

			Console.WriteLine("Stack: " + e.StackTrace);
			Console.WriteLine(".......exception: " + e.Message);
		}
	}
}
