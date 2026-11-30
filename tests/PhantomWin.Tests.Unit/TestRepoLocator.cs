using System.IO;

namespace PhantomWin.Tests.Unit;

internal static class TestRepoLocator
{
    public static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PhantomWin.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("无法定位包含 PhantomWin.sln 的仓库根目录。");
    }
}
