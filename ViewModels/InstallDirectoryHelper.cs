using System;
using System.IO;
using System.Linq;

namespace RVCInstaller.ViewModels
{
    public static class InstallDirectoryHelper
    {
        // 判断主目录（解压后主文件夹）
        // 返回主目录绝对路径
        public static string GetMainInstallDir(string installPath)
        {
            // 1. 获取一级子目录和文件
            var dirs = Directory.GetDirectories(installPath);
            var files = Directory.GetFiles(installPath);
            // 2. 只有一个目录且无文件，主目录为该子目录
            if (dirs.Length == 1 && files.Length == 0)
            {
                return dirs[0];
            }
            // 3. 多个目录，若存在 assets 则主目录为 installPath
            if (dirs.Any(d => Path.GetFileName(d).Equals("assets", StringComparison.OrdinalIgnoreCase)))
            {
                return installPath;
            }
            // 4. 兜底：返回 installPath
            return installPath;
        }
    }
}
