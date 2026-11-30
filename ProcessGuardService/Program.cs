using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
#if DEBUG
using System.IO;
using log4net.Appender;
using log4net.Config;
using log4net.Layout;
#endif

namespace ProcessGuardService
{
    static class Program
    {
        /// <summary>
        /// 应用程序的主入口点。
        /// </summary>
        static void Main()
        {
#if DEBUG
            var layout = new PatternLayout("%date %-5level %message%newline");
            layout.ActivateOptions();
            var logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            var appender = new RollingFileAppender
            {
                File = logDirectory + Path.DirectorySeparatorChar,
                AppendToFile = true,
                RollingStyle = RollingFileAppender.RollingMode.Date,
                DatePattern = "yyyyMMdd'.log'",
                StaticLogFileName = false,
                Layout = layout,
            };
            appender.ActivateOptions();
            BasicConfigurator.Configure(appender);
#endif

            ServiceBase[] ServicesToRun;
            ServicesToRun = new ServiceBase[]
            {
                new MainService()
            };
            ServiceBase.Run(ServicesToRun);
        }
    }
}
