
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using System;
using System.Collections.Generic;
using RVCInstaller.ViewModels;

namespace RVCInstaller.ViewModels;

public partial class MainWindowViewModel : ObservableObject
    // 写入错误日志到当前运行目录
{
    // 安装完成后显示“打开安装目录”按钮
    public enum InstallState
    {
        Idle,
        Installing,
        Completed,
        Error
    }

    private InstallState _currentState = InstallState.Idle;
    public InstallState CurrentState
    {
        get => _currentState;
        set => SetProperty(ref _currentState, value);
    }

    public bool IsInstallButtonVisible => CurrentState == InstallState.Idle;
    public bool IsOpenDirButtonVisible => CurrentState == InstallState.Completed;
    public bool IsRetryButtonVisible => CurrentState == InstallState.Error;
    // 错误提示属性
    public bool IsErrorTextVisible => CurrentState == InstallState.Error;
    public string ErrorText => "安装过程遇到严重错误，请点击重试按钮";
    // --- UI 绑定的属性 ---
    [ObservableProperty]
    private string _installPath = "";

    public bool IsInstalling => CurrentState == InstallState.Installing;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _progressDetails = "";
    
    [ObservableProperty]
    private double _progressValue;

    // --- 安装模式判断 ---
    // 通过条件编译来区分在线版和离线版
#if OFFLINE_BUILD
    private const bool IsOfflineMode = true;
    private const string BuildMode = "离线版";
#else
    private const bool IsOfflineMode = false;
    private const string BuildMode = "在线版";
#endif

    public string WindowTitle => $"RVC Installer ({BuildMode})";

    // --- 命令 ---
    [RelayCommand]
    private async Task SelectDirectory(Window window)
    {
        if (window?.StorageProvider == null)
            return;
        var result = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 RVC 安装目录",
            AllowMultiple = false
        });
        if (result.Count > 0)
        {
            var basePath = result[0].Path.LocalPath;
            // 在用户选择的目录下创建 RVCVB 子目录作为真正的安装目录
            var rvcvbPath = Path.Combine(basePath, "RVCVB");
            try
            {
                Directory.CreateDirectory(rvcvbPath);
                InstallPath = rvcvbPath;
            }
            catch (Exception ex)
            {
                StatusText = $"创建安装目录失败: {ex.Message}";
            }
        }
    }
    
    private async Task ShowMessageAsync(string message)
    {
        var textBlock = new Avalonia.Controls.TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(10),
            FontSize = 16,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var button = new Avalonia.Controls.Button
        {
            Content = "确定",
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Margin = new Avalonia.Thickness(0, 20, 0, 0),
            MinWidth = 80
        };
        var panel = new Avalonia.Controls.StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Children = { textBlock, button }
        };
        var dlg = new Avalonia.Controls.Window
        {
            Width = 420,
            Height = 200,
            Title = "音频设备调试",
            Content = panel,
            WindowStartupLocation = Avalonia.Controls.WindowStartupLocation.CenterOwner,
            SystemDecorations = Avalonia.Controls.SystemDecorations.None, // 无边框无工具栏
            CanResize = false // 固定大小不可变
            // ShowInTaskbar = false // 如需不在任务栏显示可加
        };
        button.Click += (_, __) => dlg.Close();
        var owner = (App.Current.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) ? desktop.MainWindow : null;
        await dlg.ShowDialog(owner);
    }
    [RelayCommand]
    private async Task Install()
    {
        if (string.IsNullOrWhiteSpace(InstallPath))
        {
            await ShowMessageAsync("错误：请先选择一个安装目录！");
            return;
        }

        CurrentState = InstallState.Installing;
        StatusText = "准备安装...";
        ProgressDetails = "";
        ProgressValue = 0;

        // 在安装前获取音频输入/输出设备名并弹窗调试
        var (originalInputDev, originalOutputDev) = GetDefaultAudioDevices();
        await ShowMessageAsync($"默认输入设备: {originalInputDev}\n默认输出设备: {originalOutputDev}");
        if (string.IsNullOrWhiteSpace(originalInputDev))
        {
            string errMsg = "未检测到有效音频输入设备，安装已中止。请检查系统音频设备。";
            WriteErrorLog(new Exception(errMsg), "AudioDevice");
            await ShowMessageAsync(errMsg);
            CurrentState = InstallState.Error;
            return;
        }

    // 调试弹窗方法


        try
        {
            // 1. 安装虚拟声卡
            StatusText = "正在安装虚拟声卡...";
            await InstallVBCableAsync(originalInputDev, originalOutputDev);
            if (IsOfflineMode) ProgressValue = 50;

            // 1.5 安装虚拟声卡后，自动切换系统默认音频设备（需nircmd.exe已存在于主目录或PATH）
            try
            {
                // 内嵌nircmd.exe，写入到临时目录再调用
                var assembly = Assembly.GetExecutingAssembly();
                var nircmdResName = "RVCInstaller.Resources.nircmd.exe";
                var nircmdPath = Path.Combine(Path.GetTempPath(), "nircmd.exe");
                if (!File.Exists(nircmdPath))
                {
                    using (var stream = assembly.GetManifestResourceStream(nircmdResName))
                    using (var fs = new FileStream(nircmdPath, FileMode.Create, FileAccess.Write))
                    {
                        stream.CopyTo(fs);
                    }
                }
                await Task.Delay(2000);
                // 处理PortAudio获取到的输出设备名，去除括号及后面内容
                string nircmdOutputDev = originalOutputDev;
                if (!string.IsNullOrWhiteSpace(nircmdOutputDev))
                {
                    int idx = nircmdOutputDev.IndexOf('(');
                    if (idx > 0)
                        nircmdOutputDev = nircmdOutputDev.Substring(0, idx).Trim();
                }
                // 切换输入设备
                var psiInput = new ProcessStartInfo
                {
                    FileName = nircmdPath,
                    Arguments = $"setdefaultsounddevice \"VoiceMeeter Output\" 0",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psiInput)?.WaitForExit(3000);
                // 切换输出设备
                if (!string.IsNullOrWhiteSpace(nircmdOutputDev))
                {
                    var psiOutput = new ProcessStartInfo
                    {
                        FileName = nircmdPath,
                        Arguments = $"setdefaultsounddevice \"{nircmdOutputDev}\" 1",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    Process.Start(psiOutput)?.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                WriteErrorLog(ex, "SwitchAudioDevice");
            }

            // 2. 检测显卡
            StatusText = "正在检测硬件...";
            var gpuType = DetectGpuType();
            string gpuDesc = gpuType switch
            {
                GpuType.NvidiaRtx50 => "NVIDIA 50系",
                GpuType.Nvidia => "NVIDIA",
                _ => "Amd/Intel"
            };
            // 3. 处理 RVC 整合包
            string rvcPackageName = gpuType switch
            {
                GpuType.NvidiaRtx50 => "RVC_RTX50.7z",
                GpuType.Nvidia => "RVC_Nvidia.7z",
                _ => "RVC_AmdIntel.7z"
            };

            bool extracted = false;
            if (IsOfflineMode)
            {
                // 离线模式：优先查找 Package 目录下的包
                string packageDir = Path.Combine(AppContext.BaseDirectory, "Package");
                string localPackagePath = Path.Combine(packageDir, rvcPackageName);
                if (File.Exists(localPackagePath))
                {
                    StatusText = $"已自动检测到您的显卡是{gpuDesc}，正在安装本地 Package 整合包...";
                    ProgressDetails = $"已安装 (0%)...";
                    await ExtractFileAsync(localPackagePath, InstallPath, p => {
                        ProgressValue = p;
                        ProgressDetails = $"已安装 ({(int)(p)}%)...";
                    });
                    extracted = true;
                }
            }
            if (!extracted)
            {
                // 在线模式：下载并解压
                string downloadUrl = gpuType switch
                {
                    GpuType.NvidiaRtx50 => "https://www.modelscope.cn/models/FlowerCry/rvc-windows-packages/resolve/master/RVC20240604RTX50.7z",
                    GpuType.Nvidia => "https://www.modelscope.cn/models/FlowerCry/rvc-windows-packages/resolve/master/RVC20240604Nvidia.7z",
                    _ => "https://www.modelscope.cn/models/FlowerCry/rvc-windows-packages/resolve/master/RVC20240604AMD_Intel.7z"
                };

                StatusText = $"已自动检测到您的显卡是{gpuDesc}，正在下载适配的整合包...";
                var downloadedFilePath = Path.Combine(Path.GetTempPath(), rvcPackageName);
                await DownloadFileAsync(downloadUrl, downloadedFilePath);

                StatusText = $"已自动检测到您的显卡是{gpuDesc}，正在安装适配的整合包...";
                ProgressDetails = $"已安装 (0%)";
                await ExtractFileAsync(downloadedFilePath, InstallPath, p => {
                    ProgressValue = p;
                    ProgressDetails = $"已安装 ({(int)(p)}%)...";
                });
                File.Delete(downloadedFilePath);
            }

            // 4. 完成
            ProgressValue = 100;


            // 写入SHAOYU.pth到主目录/assets/weights
            try
            {
                string mainDir = InstallDirectoryHelper.GetMainInstallDir(InstallPath);
                string weightsDir = Path.Combine(mainDir, "assets", "weights");
                Directory.CreateDirectory(weightsDir);
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("RVCInstaller.Resources.SHAOYU.pth"))
                using (var fs = new FileStream(Path.Combine(weightsDir, "SHAOYU.pth"), FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(fs);
                }
            }
            catch (Exception ex)
            {
                // 写入失败不影响主流程，只在调试时关注
                WriteErrorLog(ex, "WriteSHAOYUpth");
            }

            // 写入最佳 config.json
            try
            {
                string mainDir = InstallDirectoryHelper.GetMainInstallDir(InstallPath);
                string weightsDir = Path.Combine(mainDir, "assets", "weights");
                string logsDir = Path.Combine(mainDir, "logs");
                string pthPath = Path.Combine(weightsDir, "SHAOYU.pth").Replace('\\', '/');
                string indexPath = Path.Combine(logsDir, "guanguanV1.index").Replace('\\', '/');
                string configDir = Path.Combine(mainDir, "configs", "inuse");
                Directory.CreateDirectory(configDir);
                // sg_input_device 用unicode编码，防止RVC无法读取
                string sgInputDeviceUnicode = originalInputDev == null ? "" : string.Concat(originalInputDev.Select(c => c > 127 ? $"\\u{((int)c):x4}" : c.ToString()));
                string configJson = $"{{\n    \"pth_path\": \"{pthPath}\",\n    \"index_path\": \"{indexPath}\",\n    \"sg_hostapi\": \"MME\",\n    \"sg_wasapi_exclusive\": false,\n    \"sg_input_device\": \"{sgInputDeviceUnicode}\",\n    \"sg_output_device\": \"VoiceMeeter Input (VB-Audio Voi\",\n    \"sr_type\": \"sr_model\",\n    \"threhold\": -60.0,\n    \"pitch\": 12.0,\n    \"rms_mix_rate\": 0.6,\n    \"index_rate\": 0.0,\n    \"block_time\": 0.38,\n    \"crossfade_length\": 0.15,\n    \"extra_time\": 5.0,\n    \"n_cpu\": 1.0,\n    \"use_jit\": false,\n    \"use_pv\": false,\n    \"f0method\": \"rmvpe\"\n}}";
                File.WriteAllText(Path.Combine(configDir, "config.json"), configJson);
            }
            catch (Exception ex)
            {
                WriteErrorLog(ex, "WriteConfigJson");
            }

            StatusText = "安装完成！请点击下方按钮一键启动 RVC 变声器（go-realtime-gui.bat），如无反应可手动进入主目录运行。";
            CurrentState = InstallState.Completed;

            // 自动写入VoiceMeeterDefault.xml的<InputDev>和<OutputDev>，适配用户音频设备
            // try
            // {
            //     // 获取AppData\Roaming路径
            //     string appDataRoaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            //     string xmlPath = Path.Combine(appDataRoaming, "VoiceMeeterDefault.xml");
            //     if (File.Exists(xmlPath))
            //     {
            //         var xml = System.Xml.Linq.XDocument.Load(xmlPath);
            //         // 获取输入/输出设备名
            //         var (inputDev, outputDev) = GetDefaultAudioDevices();
            //         // 修改<InputDev index='1'>和<OutputDev index='1'>的name属性
            //         var inputElem = xml.Descendants("InputDev").FirstOrDefault(e => (string)e.Attribute("index") == "1");
            //         if (inputElem != null && !string.IsNullOrWhiteSpace(inputDev))
            //             inputElem.SetAttributeValue("name", inputDev);
            //         var outputElem = xml.Descendants("OutputDev").FirstOrDefault(e => (string)e.Attribute("index") == "1");
            //         if (outputElem != null)
            //             outputElem.SetAttributeValue("name", outputDev);
            //         xml.Save(xmlPath);
            //     }
            // }
            // catch (Exception ex)
            // {
            //     System.Diagnostics.Debug.WriteLine($"自动写入VoiceMeeterDefault.xml失败: {ex}");
            // }
        }
        catch (Exception ex)
        {
            // 写入日志文件到当前运行目录
            try
            {
                var logPath = Path.Combine(AppContext.BaseDirectory, $"RVCInstaller_Error_{DateTime.Now:yyyyMMdd_HHmmss}.log");
                File.WriteAllText(logPath, ex.ToString());
            }
            catch { /* ignore logging errors */ }
            StatusText = $"安装失败，详细信息已写入日志文件。";
            CurrentState = InstallState.Error;
        }
        // finally 块不再设置状态变量，避免覆盖 catch 或 try 的设置

  
    }

     [RelayCommand]
    private void RetryInstall()
    {
        // 只在出错时才允许重置所有状态，否则防止误触导致界面回到初始
        if (CurrentState == InstallState.Error)
        {
            CurrentState = InstallState.Idle;
            StatusText = "";
            ProgressDetails = "";
            ProgressValue = 0;
        }
    }
    [RelayCommand]
    private void OpenInstallDirectory()
    {
        // 打开主目录下 go-realtime-gui.bat，确保工作目录正确
        if (!string.IsNullOrWhiteSpace(InstallPath) && Directory.Exists(InstallPath))
        {
            string mainDir = InstallDirectoryHelper.GetMainInstallDir(InstallPath);
            string batPath = Path.Combine(mainDir, "go-realtime-gui.bat");
            if (File.Exists(batPath))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = batPath,
                    UseShellExecute = true,
                    WorkingDirectory = mainDir
                };
                Process.Start(psi);
            }
            else
            {
                // 如果没有bat则打开主目录
                Process.Start(new ProcessStartInfo { FileName = mainDir, UseShellExecute = true });
            }
        }
    }

    // --- 核心功能方法 ---

    // 使用PortAudioSharp2获取默认输入/输出音频设备名
    private (string inputDev, string outputDev) GetDefaultAudioDevices()
    {
        try
        {
            PortAudioSharp.PortAudio.Initialize();
            int inputIndex = PortAudioSharp.PortAudio.DefaultInputDevice;
            int outputIndex = PortAudioSharp.PortAudio.DefaultOutputDevice;
            string inputName = null;
            string outputName = null;
            if (inputIndex >= 0)
            {
                var info = PortAudioSharp.PortAudio.GetDeviceInfo(inputIndex);
                inputName = info.name;
            }
            if (outputIndex >= 0)
            {
                var info = PortAudioSharp.PortAudio.GetDeviceInfo(outputIndex);
                outputName = info.name;
            }
            PortAudioSharp.PortAudio.Terminate();
            return (inputName, outputName);
        }
        catch (Exception ex)
        {
            WriteErrorLog(ex, "PortAudio");
            return (null, null);
        }
    }

    private async Task InstallVBCableAsync(string originalInputDev, string originalOutputDev)
    {
        // 检查voicemeeter.exe是否已存在，存在则跳过安装，仅启动GUI
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string voicemeeterGuiPath = Path.Combine(programFilesX86, "VB", "Voicemeeter", "voicemeeter.exe");
        bool needInstall = !File.Exists(voicemeeterGuiPath);

        if (needInstall)
        {
            // 释放Voicemeeter8Setup.exe到临时目录并静默安装
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = "RVCInstaller.Resources.Voicemeeter8Setup.exe"; // 确保命名空间正确
            var tempFilePath = Path.Combine(Path.GetTempPath(), "Voicemeeter8Setup.exe");
            using (var stream = assembly.GetManifestResourceStream(resourceName))
            using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write))
            {
                await stream.CopyToAsync(fileStream);
            }

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = tempFilePath,
                    Arguments = "-h -install", // 静默安装参数，需要确认
                    UseShellExecute = true,
                    Verb = "runas" // 请求管理员权限
                }
            };
            process.Start();
            await process.WaitForExitAsync();
            File.Delete(tempFilePath);
        }

        // 安装后或已存在，先写VoiceMeeterDefault.xml（如无则解包资源），再启动GUI
        try
        {
            // 获取AppData\Roaming路径
            string appDataRoaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string xmlPath = Path.Combine(appDataRoaming, "VoiceMeeterDefault.xml");
            if (!File.Exists(xmlPath))
            {
                // 从内嵌资源写出
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("RVCInstaller.Resources.VoiceMeeterDefault.xml"))
                using (var fs = new FileStream(xmlPath, FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(fs);
                    fs.Flush();
                }
                // 等待文件系统写入完成，防止后续读取时内容为空
                System.Threading.Thread.Sleep(100);
            }
            // 只有文件存在且内容非空时才读写
            if (File.Exists(xmlPath) && new FileInfo(xmlPath).Length > 0)
            {
                var xml = System.Xml.Linq.XDocument.Load(xmlPath);
                // 用安装虚拟声卡前的原始设备名写入
                var inputElem = xml.Descendants("InputDev").FirstOrDefault(e => (string)e.Attribute("index") == "1");
                if (inputElem != null && !string.IsNullOrWhiteSpace(originalInputDev))
                    // inputElem.SetAttributeValue("name", originalInputDev);
                     inputElem.SetAttributeValue("name", "-");
                var outputElem = xml.Descendants("OutputDev").FirstOrDefault(e => (string)e.Attribute("index") == "1");
                if (outputElem != null && !string.IsNullOrWhiteSpace(originalOutputDev))
                    outputElem.SetAttributeValue("name", originalOutputDev);
                xml.Save(xmlPath);
            }
        }
        catch (Exception ex)
        {
            WriteErrorLog(ex, "WriteVoiceMeeterDefaultXml");
        }

        // 再启动GUI
        if (File.Exists(voicemeeterGuiPath))
        {
            Process.Start(new ProcessStartInfo { FileName = voicemeeterGuiPath, UseShellExecute = true });
        }

        // 安装后自动切换音频设备（输入：VoiceMeeter Output，输出：PortAudio检测到的原始默认输出设备）
        try
        {
            // 获取PortAudio默认输出设备名
            var (_, defaultOutputDev) = GetDefaultAudioDevices();
            // nircmd.exe应已在主目录或资源中，释放到临时目录
            var assembly = Assembly.GetExecutingAssembly();
            var nircmdResName = "RVCInstaller.Resources.nircmd.exe";
            var nircmdPath = Path.Combine(Path.GetTempPath(), "nircmd.exe");
            if (!File.Exists(nircmdPath))
            {
                using (var stream = assembly.GetManifestResourceStream(nircmdResName))
                using (var fs = new FileStream(nircmdPath, FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(fs);
                }
            }
            // 切换输入设备为VoiceMeeter Output
            var psiInput = new ProcessStartInfo
            {
                FileName = nircmdPath,
                Arguments = "setdefaultsounddevice \"VoiceMeeter Output\" 0",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psiInput)?.WaitForExit();

            // 切换输出设备为PortAudio检测到的原始默认输出设备
            if (!string.IsNullOrWhiteSpace(defaultOutputDev))
            {
                var psiOutput = new ProcessStartInfo
                {
                    FileName = nircmdPath,
                    Arguments = $"setdefaultsounddevice \"{defaultOutputDev}\" 1",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psiOutput)?.WaitForExit();
            }
        }
        catch (Exception ex)
        {
            WriteErrorLog(ex, "NircmdSwitchAudio");
        }
    }

    private enum GpuType { Nvidia, NvidiaRtx50, AmdOrIntel }
    private GpuType DetectGpuType()
    {
        try
        {
            // 1. 运行 PowerShell 获取显卡信息
            string script = "Get-WmiObject -Class CIM_VideoController | Select-Object -ExpandProperty Name";
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -Command \"{script}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var gpuNames = new List<string>();
            using (var proc = Process.Start(psi))
            {
                string? line;
                while ((line = proc.StandardOutput.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        gpuNames.Add(line.Trim());
                }
                proc.WaitForExit(5000); // 最多等5秒
            }
            // 优先判断NVIDIA RTX 50系列
            foreach (var name in gpuNames)
            {
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && name.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var rtxMatch = System.Text.RegularExpressions.Regex.Match(name, @"RTX ?(\d{2,4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (rtxMatch.Success && int.TryParse(rtxMatch.Groups[1].Value, out int modelNum) && modelNum >= 5000 && modelNum < 6000)
                    {
                        return GpuType.NvidiaRtx50;
                    }
                    else
                    {
                        return GpuType.Nvidia;
                    }
                }
            }
            // 其次判断普通NVIDIA
            foreach (var name in gpuNames)
            {
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    return GpuType.Nvidia;
            }
        }
        catch { /* 失败时默认为Amd/Intel */ }
        return GpuType.AmdOrIntel;
    }

    // 支持断点续传和显示速度的下载方法
    private async Task DownloadFileAsync(string url, string destinationPath, int maxRetry = 5)
    {
        long existingLength = 0;
        if (File.Exists(destinationPath))
        {
            var fileInfo = new FileInfo(destinationPath);
            existingLength = fileInfo.Length;
        }

        int retry = 0;
        // 使用1MB缓冲区
        const int bufferSize = 1024 * 1024;
        while (retry < maxRetry)
        {
            try
            {
                using var client = new HttpClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                if (existingLength > 0)
                {
                    client.DefaultRequestHeaders.Range = new System.Net.Http.Headers.RangeHeaderValue(existingLength, null);
                }
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // 已经下载完毕
                    ProgressValue = 100;
                    ProgressDetails = "下载已完成（断点续传）";
                    return;
                }
                response.EnsureSuccessStatusCode();

                var totalBytes = (response.Content.Headers.ContentLength ?? -1L) + existingLength;
                var totalBytesRead = existingLength;
                var lastBytesRead = existingLength;
                var lastTime = DateTime.Now;

                using (var contentStream = await response.Content.ReadAsStreamAsync())
                using (var fileStream = new FileStream(destinationPath, FileMode.Append, FileAccess.Write, FileShare.None, bufferSize, true))
                {
                    var buffer = new byte[bufferSize];
                    int bytesRead;
                    while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, bytesRead);
                        totalBytesRead += bytesRead;
                        var now = DateTime.Now;
                        var timeSpan = (now - lastTime).TotalSeconds;
                        if (timeSpan >= 1)
                        {
                            double speedBytes = (totalBytesRead - lastBytesRead) / timeSpan;
                            string speedStr;
                            if (speedBytes >= 1024 * 1024 * 1024)
                                speedStr = $"{speedBytes / 1024 / 1024 / 1024:F2} GB/s";
                            else if (speedBytes >= 1024 * 1024)
                                speedStr = $"{speedBytes / 1024 / 1024:F2} MB/s";
                            else if (speedBytes >= 1024)
                                speedStr = $"{speedBytes / 1024:F2} KB/s";
                            else
                                speedStr = $"{speedBytes:F2} B/s";
                            ProgressValue = totalBytes > 0 ? (double)totalBytesRead / totalBytes * 100 : 0;
                            ProgressDetails = $"{totalBytesRead / 1024 / 1024.0:F2} MB / {totalBytes / 1024 / 1024.0:F2} MB  速度: {speedStr}";
                            lastBytesRead = totalBytesRead;
                            lastTime = now;
                        }
                    }
                    // 最后一次刷新
                    if (totalBytes > 0)
                    {
                        ProgressValue = (double)totalBytesRead / totalBytes * 100;
                        ProgressDetails = $"{totalBytesRead / 1024 / 1024.0:F2} MB / {totalBytes / 1024 / 1024.0:F2} MB  速度: 0 B/s";
                    }
                }
                return;
            }
            catch (Exception ex)
            {
                retry++;
                ProgressDetails = $"下载失败，正在重试({retry}/{maxRetry})... {ex.Message}";
                await Task.Delay(2000 * retry); // 递增等待
            }
        }
        throw new Exception($"多次重试后下载失败，请检查网络连接。");
    }

    // private async Task ExtractResourceAsync(string resourceName, string destination, Action<double> onProgress)
    // {
    //     var assembly = Assembly.GetExecutingAssembly();
    //     var fullResourceName = $"RVC_Installer.Resources.{resourceName}";
    //     using (var stream = assembly.GetManifestResourceStream(fullResourceName))
    //     {
    //         await ExtractFromStreamAsync(stream, destination, onProgress);
    //     }
    // }

    // 用内嵌7za.exe解压，速度快且兼容性好
    private async Task ExtractFileAsync(string filePath, string destination, Action<double> onProgress)
    {
        // 1. 释放7za.exe和7z.dll到临时目录
        string exeName = "rvc_7za.exe";
        string dllName = "7z.dll";
        string tempExePath = Path.Combine(Path.GetTempPath(), exeName);
        string tempDllPath = Path.Combine(Path.GetTempPath(), dllName);
        var assembly = Assembly.GetExecutingAssembly();
        // 先写出7z.dll
        if (!File.Exists(tempDllPath))
        {
            using (var stream = assembly.GetManifestResourceStream("RVCInstaller.Resources.7z.dll"))
            using (var fs = new FileStream(tempDllPath, FileMode.Create, FileAccess.Write))
            {
                await stream.CopyToAsync(fs);
            }
        }
        // 再写出7za.exe
        if (!File.Exists(tempExePath))
        {
            using (var stream = assembly.GetManifestResourceStream("RVCInstaller.Resources.7za.exe"))
            using (var fs = new FileStream(tempExePath, FileMode.Create, FileAccess.Write))
            {
                await stream.CopyToAsync(fs);
            }
        }
        // 2. 启动7za解压进程
        var psi = new ProcessStartInfo
        {
            FileName = tempExePath,
            Arguments = $"x \"{filePath}\" -o\"{destination}\" -y",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var proc = Process.Start(psi);
        var random = new Random();
        double progress = 0;
        bool finished = false;
        // 用 Task.Run 监控进程结束，避免 UI await 被中断
        var waitTask = Task.Run(() =>
        {
            proc.WaitForExit();
            finished = true;
        });
        while (!finished && progress < 99)
        {
            int delay = random.Next(1200, 3200);
            await Task.Delay(delay);
            double step = random.Next(1, 6);
            progress = Math.Min(progress + step, 99);
            var p = progress;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => onProgress?.Invoke(p));
        }
        // 等待进程彻底结束
        await waitTask;

        // 如果进度条未到100，且提前解压完成，则用3秒内+1+1缓慢补满
        if (progress < 100)
        {
            double start = progress;
            double end = 100;
            int steps = (int)(end - start);
            if (steps > 0)
            {
                int totalMs = 3000;
                int delayMs = totalMs / steps;
                for (int i = 1; i <= steps; i++)
                {
                    double val = start + i;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => onProgress?.Invoke(val));
                    await Task.Delay(delayMs);
                }
            }
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(() => onProgress?.Invoke(100));
    }

    // 资源解压（支持直接流解压 7z，如果流可 seek，否则回退到写临时文件）
    private async Task ExtractResourceAsync(string resourceName, string destination, Action<double> onProgress)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var fullResourceName = $"RVCInstaller.Resources.{resourceName}";
        using (var stream = assembly.GetManifestResourceStream(fullResourceName))
        {
            if (stream != null && stream.CanSeek)
            {
                await Task.Run(() =>
                {
                    using (var archive = ArchiveFactory.Open(stream))
                    {
                        var entries = archive.Entries.Where(e => !e.IsDirectory).ToList();
                        long totalSize = entries.Sum(e => e.Size);
                        long extractedSize = 0;
                        foreach (var entry in entries)
                        {
                            entry.WriteToDirectory(destination, new ExtractionOptions { ExtractFullPath = true, Overwrite = true });
                            extractedSize += entry.Size;
                            onProgress?.Invoke(Math.Min(100, (double)extractedSize / totalSize * 100));
                        }
                        onProgress?.Invoke(100);
                    }
                });
            }
            else
            {
                // 回退到写临时文件
                var temp7zPath = Path.Combine(Path.GetTempPath(), resourceName);
                using (var fileStream = new FileStream(temp7zPath, FileMode.Create, FileAccess.Write))
                {
                    await stream.CopyToAsync(fileStream);
                }
                await ExtractFileAsync(temp7zPath, destination, onProgress);
                File.Delete(temp7zPath);
            }
        }
    }
    // 写入错误日志到当前运行目录
    private void WriteErrorLog(Exception ex, string? tag = null)
    {
        try
        {
            string logName = tag == null
                ? $"RVCInstaller_Error_{DateTime.Now:yyyyMMdd_HHmmss}.log"
                : $"RVCInstaller_Error_{tag}_{DateTime.Now:yyyyMMdd_HHmmss}.log";
            var logPath = Path.Combine(AppContext.BaseDirectory, logName);
            File.WriteAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]  {ex.ToString()}");
        }
        catch { /* ignore logging errors */ }
    }
}
