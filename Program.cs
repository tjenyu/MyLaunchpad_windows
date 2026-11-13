using System;

namespace MyLaunchpad
{
    public static class Program
    {
        [STAThread]
        public static int Main()
        {
            var app = new App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            return app.Run();
        }
    }
}
