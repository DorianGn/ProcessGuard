using ProcessGuard.Common.Models;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace ProcessGuard.Common.Utility
{
    /// <summary>
    /// 用于操作配置文件的类
    /// </summary>
    public class ConfigHelper
    {
        private const int MoveFileReplaceExisting = 1;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

        /// <summary>
        /// 初始化配置配置，如果没有文件，则创建，如果已经有文件，则从里面初始化配置内容
        /// </summary>
        public static ObservableCollection<ConfigItem> LoadConfigFile()
        {
            return LoadConfigFile(out _);
        }

        public static ObservableCollection<ConfigItem> LoadConfigFile(out bool trustedForSystemStartup)
        {
            var configFilePath = GetAppDataFilePath(Constants.CONFIG_FILE_NAME);

            trustedForSystemStartup = false;
            if (!File.Exists(configFilePath))
            {
                return new ObservableCollection<ConfigItem>();
            }

            using (var stream = new FileStream(configFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                var security = stream.GetAccessControl();
                var owner = security.GetOwner(typeof(SecurityIdentifier));
                var allowedRules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                    .ToList();
                trustedForSystemStartup = IsSystemStartupPrincipal(owner)
                    && security.AreAccessRulesProtected
                    && allowedRules.Count > 0
                    && allowedRules.All(rule => IsSystemStartupPrincipal(rule.IdentityReference));

                return reader.ReadToEnd().DeserializeObject<ObservableCollection<ConfigItem>>()
                    ?? new ObservableCollection<ConfigItem>();
            }
        }

        /// <summary>
        /// Initialize the global config from the configuration file
        /// </summary>
        public static GlobalConfig LoadGlobalConfigFile()
        {
            var configFilePath = GetAppDataFilePath(Constants.GLOBAL_CONFIG_FILE_NAME);

            if (!File.Exists(configFilePath))
            {
                File.WriteAllText(configFilePath, "");
            }

            var json = File.ReadAllText(configFilePath);
            var result = json.DeserializeObject<GlobalConfig>();

            return result ?? new GlobalConfig();
        }

        /// <summary>
        /// 保存配置项
        /// </summary>
        /// <param name="configItems">配置项实体集合</param>
        public static void SaveConfigs(ObservableCollection<ConfigItem> configItems)
        {
            var configFilePath = GetAppDataFilePath(Constants.CONFIG_FILE_NAME);
            var security = new FileSecurity();
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.SetOwner(administrators);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));

            var temporaryPath = configFilePath + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(configItems.Serialize());
                }

                // Rename the secured file in place so it keeps its owner and access rules.
                if (!MoveFileEx(temporaryPath, configFilePath, MoveFileReplaceExisting))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static bool IsSystemStartupPrincipal(IdentityReference identity)
        {
            return identity is SecurityIdentifier sid
                && (sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                    || sid.IsWellKnown(WellKnownSidType.LocalSystemSid));
        }

        /// <summary>
        /// Save global configurations
        /// </summary>
        /// <param name="config">The global config instance</param>
        public static void SaveGlobalConfigs(GlobalConfig config)
        {
            var configFilePath = GetAppDataFilePath(Constants.GLOBAL_CONFIG_FILE_NAME);
            File.WriteAllText(configFilePath, config.Serialize());
        }

        /// <summary>
        /// 获取在AppData目录的文件位置
        /// </summary>
        /// <param name="fileName">文件名</param>
        /// <returns></returns>
        public static string GetAppDataFilePath(string fileName)
        {
            var folderPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Constants.PROCESS_GUARD_SERVICE);

            if (!Directory.Exists(folderPath))
            {
                Directory.CreateDirectory(folderPath);
            }

            return Path.Combine(folderPath, fileName);
        }
    }
}
