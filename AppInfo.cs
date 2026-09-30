using System.Reflection;

namespace FTS_Simulator
{
    /// <summary>
    /// App name/version read from the assembly's own version metadata
    /// (AssemblyVersion/AssemblyFileVersion) instead of a loose file.
    ///
    /// This version is set either:
    ///   - by MSBuild directly, via &lt;Version&gt;1.0.0&lt;/Version&gt; in the .csproj, or
    ///   - by OpenTAP's packaging step (SetAssemblyInfo Attributes="Version" in
    ///     package.xml), IF FTS_Simulator.exe is built via `tap package create`
    ///     — SetAssemblyInfo has no effect on a plain `dotnet build`/VS build.
    /// </summary>
    public static class AppInfo
    {
        public const string Name = "FTS_SIMULATOR";

        public static string Version { get; }
        public static string Title { get; }

        static AppInfo()
        {
            var asmVersion = Assembly.GetExecutingAssembly().GetName().Version;
            Version = asmVersion != null ? asmVersion.ToString(3) : "0.0.0"; // "1.0.0" (Major.Minor.Build)

            Title = $"{Name} V{Version}";
        }
    }
}
