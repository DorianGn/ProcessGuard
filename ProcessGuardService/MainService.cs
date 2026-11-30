using ProcessGuard.Common;
using ProcessGuard.Common.Models;
using ProcessGuard.Common.Utility;
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
#if DEBUG
using System.Collections.Generic;
using log4net;
#endif

namespace ProcessGuardService
{
    public partial class MainService : ServiceBase
    {
        private Task _guardianTask = null;
        private NamedPipeServerStream _namedPipeServer = null;
        private readonly ConcurrentDictionary<string, ConfigItemWithProcessId> _startedProcesses = new ConcurrentDictionary<string, ConfigItemWithProcessId>();
        private readonly ConcurrentDictionary<string, ConfigItemWithProcessId> _changedProcesses = new ConcurrentDictionary<string, ConfigItemWithProcessId>();
#if DEBUG
        private static readonly ILog StartupLog = LogManager.GetLogger(typeof(MainService));
        private readonly Dictionary<string, Tuple<string, int, DateTime>> _startupWarnings = new Dictionary<string, Tuple<string, int, DateTime>>();
#endif

        public MainService()
        {
            InitializeComponent();
            AutoLog = false;
        }

        private bool _running;

        protected override void OnStart(string[] args)
        {
            _running = true;
            _guardianTask = Task.Factory.StartNew(StartGuardian, TaskCreationOptions.LongRunning);
            _ = Task.Factory.StartNew(StartNamedPipeServer, TaskCreationOptions.LongRunning);
        }

        private void StartGuardian()
        {
            LoadConfig();

            while (_running)
            {
                Thread.Sleep(3000);

                foreach (var keyValuePair in _startedProcesses)
                {
                    var config = keyValuePair.Value;

                    if (config.ProcessId > 0)
                    {
                        try
                        {
                            using (var process = Process.GetProcessById(config.ProcessId))
                            {
                                // Just for dispose
                            }
                        }
                        catch (Exception)
                        {
                            // The process has not started, should be restarted
                            config.ProcessId = 0;
                        }
                    }

                    if (config.ProcessId <= 0)
                    {
                        var startFilePath = config.EXEFullPath;

                        if (File.Exists(startFilePath))
                        {
                            var processId = StartConfiguredProcess(config);

                            if (processId > 0)
                            {
                                ResetStartupWarning(config.Id);
                                LogStartupSuccess(config, processId);
                                config.ProcessId = processId;
                                if (config.OnlyOpenOnce)
                                {
                                    _changedProcesses.TryAdd(keyValuePair.Key, new ConfigItemWithProcessId
                                    {
                                        Id = config.Id,
                                        ChangeType = ChangeType.Remove,
                                    });
                                }
                            }
                        }
                    }
                }

                var changeInfos = _changedProcesses.ToList();

                foreach (var changeInfo in changeInfos)
                {
                    if (changeInfo.Value.ChangeType.HasFlag(ChangeType.Stop))
                    {
                        try
                        {
                            _startedProcesses.TryGetValue(changeInfo.Key, out var startedProcess);
                            if (startedProcess != null && startedProcess.ProcessId > 0)
                            {
                                using (var process = Process.GetProcessById(startedProcess.ProcessId))
                                {
                                    process.Kill();
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // do nothing
                        }
                    }

                    if (changeInfo.Value.ChangeType.HasFlag(ChangeType.Start))
                    {
                        ResetStartupWarning(changeInfo.Key);
                        _startedProcesses[changeInfo.Key] = changeInfo.Value;
                    }

                    if (changeInfo.Value.ChangeType.HasFlag(ChangeType.Remove))
                    {
                        ResetStartupWarning(changeInfo.Key);
                        _startedProcesses.TryRemove(changeInfo.Key, out _);
                    }

                    _changedProcesses.TryRemove(changeInfo.Key, out _);
                }
            }
        }

        private int StartConfiguredProcess(ConfigItem config)
        {
            var workingDirectory = Path.GetDirectoryName(config.EXEFullPath);
            if (!config.RunInBackground)
            {
                if (!ApplicationLoader.StartProcessInSession0(config.EXEFullPath, workingDirectory, out var processInfo,
                    out var failedOperation, out var errorCode, config.Minimize,
                    string.IsNullOrEmpty(config.StartupParams) ? null : $" {config.StartupParams}", config.NoWindow))
                {
                    LogStartupFailure(config, failedOperation, errorCode);
                    return 0;
                }

                return (int)processInfo.dwProcessId;
            }

            if (config.EXEFullPath.Length < 4 || config.EXEFullPath[1] != ':' || config.EXEFullPath[2] != '\\'
                || !string.Equals(Path.GetExtension(config.EXEFullPath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            try
            {
                using (var process = Process.Start(new ProcessStartInfo
                {
                    FileName = config.EXEFullPath,
                    Arguments = config.StartupParams ?? string.Empty,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }))
                {
                    return process?.Id ?? 0;
                }
            }
            catch (Win32Exception ex)
            {
                LogStartupFailure(config, "Process.Start", ex.NativeErrorCode);
                return 0;
            }
        }

        [Conditional("DEBUG")]
        private void ResetStartupWarning(string configId)
        {
#if DEBUG
            _startupWarnings.Remove(configId);
#endif
        }

        [Conditional("DEBUG")]
        private static void LogStartupSuccess(ConfigItem config, int processId)
        {
#if DEBUG
            StartupLog.InfoFormat("Started '{0}' (PID {1}).", config.EXEFullPath, processId);
#endif
        }

        [Conditional("DEBUG")]
        private void LogStartupFailure(ConfigItem config, string operation, int errorCode)
        {
#if DEBUG
            var now = DateTime.UtcNow;
            if (_startupWarnings.TryGetValue(config.Id, out var previous)
                && previous.Item1 == operation && previous.Item2 == errorCode
                && now - previous.Item3 < TimeSpan.FromMinutes(5))
            {
                return;
            }

            _startupWarnings[config.Id] = Tuple.Create(operation, errorCode, now);
            StartupLog.ErrorFormat("Could not start '{0}'. {1} failed with Win32 error {2}: {3}",
                config.EXEFullPath, operation, errorCode, new Win32Exception(errorCode).Message);
#endif
        }

        /// <summary>
        /// Load the config file content to the dictionary
        /// </summary>
        private void LoadConfig()
        {
            var configList = ConfigHelper.LoadConfigFile(out var trustedForSystemStartup);

            foreach (var item in configList)
            {
                if (item.Started && item.StartOnBoot && (!item.RunInBackground || trustedForSystemStartup))
                {
                    _startedProcesses[item.Id] = new ConfigItemWithProcessId
                    {
                        EXEFullPath = item.EXEFullPath,
                        Id = item.Id,
                        Minimize = item.Minimize,
                        NoWindow = item.NoWindow,
                        StartOnBoot = item.StartOnBoot,
                        RunInBackground = item.RunInBackground,
                        OnlyOpenOnce = item.OnlyOpenOnce,
                        ProcessName = item.ProcessName,
                        Started = item.Started,
                        StartupParams = item.StartupParams,
                    };
                }
            }
        }

        /// <summary>
        /// Start the NamedPipeServer, listen to the changes of the config
        /// </summary>
        private void StartNamedPipeServer()
        {
            _namedPipeServer = CreateCommandPipe();
            _namedPipeServer.WaitForConnection();
            StreamReader reader = new StreamReader(_namedPipeServer);

            while (_running)
            {
                try
                {
                    var line = reader.ReadLine();
                    if (line == null)
                    {
                        throw new IOException("The client disconnected");
                    }

                    var config = line.DeserializeObject<ConfigItemWithProcessId>();
                    if (config == null || string.IsNullOrEmpty(config.Id))
                    {
                        continue;
                    }

                    if (config.UpdateRunningOnly && !_startedProcesses.ContainsKey(config.Id))
                    {
                        continue;
                    }

                    if (config.Started)
                    {
                        config.ChangeType = ChangeType.Start;

                        if (_startedProcesses.ContainsKey(config.Id))
                        {
                            config.ChangeType |= ChangeType.Stop;
                        }
                    }
                    else
                    {
                        config.ChangeType = ChangeType.Stop | ChangeType.Remove;
                    }

                    _changedProcesses[config.Id] = config;
                }
                catch (IOException)
                {
                    _namedPipeServer.Dispose();
                    reader.Dispose();
                    if (!_running)
                    {
                        break;
                    }

                    _namedPipeServer = CreateCommandPipe();
                    _namedPipeServer.WaitForConnection();
                    reader = new StreamReader(_namedPipeServer);
                }
            }
        }

        private static NamedPipeServerStream CreateCommandPipe()
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sidType in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            {
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sidType, null),
                    PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            return new NamedPipeServerStream(Constants.PROCESS_GUARD_SERVICE, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
        }

        protected override void OnStop()
        {
            _running = false;
            _namedPipeServer?.Dispose();
            while (!_guardianTask.IsCompleted)
            {
                Thread.Sleep(1);
            }
        }
    }
}
