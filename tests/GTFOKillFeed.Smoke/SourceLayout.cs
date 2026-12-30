using System;
using System.IO;

// Resolves the production source directory in both trees this repository is tested in:
// the public layout (src/GTFOKillFeed.csproj with sources under src/HawChow.GTFOKillFeed/)
// and the author layout (project file and sources in the same directory).
internal static class SourceLayout
{
    internal static DirectoryInfo ProjectDir()
    {
        DirectoryInfo dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GTFOKillFeed.csproj"))) return dir;
            if (File.Exists(Path.Combine(dir.FullName, "src", "GTFOKillFeed.csproj")))
                return new DirectoryInfo(Path.Combine(dir.FullName, "src"));
            dir = dir.Parent;
        }
        return null;
    }

    internal static DirectoryInfo SourceDir()
    {
        DirectoryInfo project = ProjectDir();
        if (project == null) return null;
        string nested = Path.Combine(project.FullName, "HawChow.GTFOKillFeed");
        return Directory.Exists(nested) ? new DirectoryInfo(nested) : project;
    }
}
