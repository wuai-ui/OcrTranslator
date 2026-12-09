using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Windows.AI.MachineLearning;
using RapidOcrNet;

namespace OcrTranslator.Services;

/// <summary>
/// 本地 ONNX 离线推理硬件加速服务（Windows ML ExecutionProviderCatalog + ONNX Runtime 1.29 插件式 EP + CUDA 兜底）：
/// - 零安装包体积增重：直接复用 Windows App SDK 2.5 内置的 Windows ML 与 OnnxRuntime 1.29 动态插件架构；
/// - 智能模式（auto）：检测到独立显卡（NVIDIA / AMD / Intel Arc）且有可用 GPU EP 时自动启用 GPU，公司纯 CPU/核显电脑无感走高速多线程 CPU；
/// - 优先 GPU 模式（gpu）：任意可用 GPU EP（含核显 / WinML / CUDA / DML）均尝试启用，任何异常自动静默回退 CPU；
/// - 仅 CPU 模式（cpu）：100% 沿用原始多线程 CPU 路径。
/// </summary>
public sealed class HardwareAccelerationService
{
    public const string ModeAuto = "auto";
    public const string ModeGpu = "gpu";
    public const string ModeCpu = "cpu";

    private const uint VendorNvidia = 0x10DE;
    private const uint VendorAmd = 0x1002;
    private const uint VendorIntel = 0x8086;
    private const uint VendorMicrosoft = 0x1414;

    private readonly SemaphoreSlim _registerLock = new(1, 1);
    private readonly HashSet<string> _registeredEpNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _passiveRegisteredAuto;
    private bool _passiveRegisteredAll;

    public static string NormalizeMode(string? mode)
    {
        if (string.Equals(mode, ModeGpu, StringComparison.OrdinalIgnoreCase)) return ModeGpu;
        if (string.Equals(mode, ModeCpu, StringComparison.OrdinalIgnoreCase)) return ModeCpu;
        return ModeAuto;
    }

    public static bool IsDiscreteGpuVendor(uint vendorId, string? discreteMeta)
    {
        if (vendorId == VendorMicrosoft) return false;
        if (string.Equals(discreteMeta, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(discreteMeta, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        return vendorId is VendorNvidia or VendorAmd;
    }

    public static string FormatVendorName(uint vendorId, string? vendorName) => vendorId switch
    {
        VendorNvidia => "NVIDIA",
        VendorAmd => "AMD",
        VendorIntel => "Intel",
        VendorMicrosoft => "Microsoft Basic",
        _ => string.IsNullOrWhiteSpace(vendorName) ? $"GPU(0x{vendorId:X4})" : vendorName.Trim(),
    };

    /// <summary>
    /// 轻量注册系统已就绪的认证 Windows ML 执行提供程序（不主动联网下载）：
    /// - cpu 模式：完全跳过，零加载开销；
    /// - auto 模式：先检查本机是否存在独立显卡（NVIDIA / AMD / Intel 独显），无独显（如仅 Intel 核显）直接跳过，
    ///   彻底避免把 ~250MB 的 Intel OpenVINO 与 igc64.dll 核显编译器误载入内存。
    /// </summary>
    public async Task RegisterReadyProvidersAsync(string? accelMode = ModeAuto, CancellationToken ct = default)
    {
        string mode = NormalizeMode(accelMode);
        if (mode == ModeCpu) return;

        bool allowIntegrated = mode == ModeGpu;
        if (!allowIntegrated && _passiveRegisteredAuto) return;
        if (allowIntegrated && _passiveRegisteredAll) return;

        await _registerLock.WaitAsync(ct);
        try
        {
            if (!allowIntegrated && _passiveRegisteredAuto) return;
            if (allowIntegrated && _passiveRegisteredAll) return;

            await Task.Run(() =>
            {
                if (!allowIntegrated && !HasDiscreteGpuDevice(OrtEnv.Instance()))
                {
                    Logger.Info("HwAccel", "智能模式：未检测到独立显卡，跳过加载 Windows ML / OpenVINO 核显插件（节省 ~300MB 内存）");
                    _passiveRegisteredAuto = true;
                    return;
                }

                RegisterWinMlProvidersCore(downloadMissing: false, allowIntegrated: allowIntegrated, progress: null);
                _passiveRegisteredAuto = true;
                if (allowIntegrated) _passiveRegisteredAll = true;
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn("HwAccel", $"Windows ML 已就绪插件扫描跳过（将回退内置 EP/CPU）: {ex.Message}");
            _passiveRegisteredAuto = true;
            if (allowIntegrated) _passiveRegisteredAll = true;
        }
        finally
        {
            _registerLock.Release();
        }
    }

    /// <summary>
    /// 主动调用 Windows ML ExecutionProviderCatalog 检测并按需准备本机显卡对应的微软认证加速插件（由控制中心按钮触发）。
    /// </summary>
    public async Task<string> EnsureCertifiedProvidersAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        await _registerLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                string summary = RegisterWinMlProvidersCore(downloadMissing: true, allowIntegrated: true, progress: progress);
                _passiveRegisteredAuto = true;
                _passiveRegisteredAll = true;
                return summary;
            }, ct);
        }
        finally
        {
            _registerLock.Release();
        }
    }

    private string RegisterWinMlProvidersCore(bool downloadMissing, bool allowIntegrated, IProgress<string>? progress)
    {
        try
        {
            var catalog = ExecutionProviderCatalog.GetDefault();
            if (catalog == null)
                return "当前系统未启用 Windows ML Catalog（将按需使用内置 CUDA/CPU）";

            if (downloadMissing)
            {
                progress?.Report("正在向 Windows ML 检测并准备本机显卡加速插件…");
                catalog.EnsureAndRegisterCertifiedAsync().AsTask().GetAwaiter().GetResult();
            }
            else
            {
                try
                {
                    catalog.RegisterCertifiedAsync().AsTask().GetAwaiter().GetResult();
                }
                catch { /* 非致命，继续检查 FindAllProviders 中已 Ready 的项 */ }
            }

            var providers = catalog.FindAllProviders();
            var ortEnv = OrtEnv.Instance();
            var names = new List<string>();

            if (providers != null)
            {
                foreach (var ep in providers)
                {
                    if (ep == null || string.IsNullOrWhiteSpace(ep.Name)) continue;
                    if (ep.ReadyState != ExecutionProviderReadyState.Ready) continue;
                    if (string.IsNullOrWhiteSpace(ep.LibraryPath) || !File.Exists(ep.LibraryPath)) continue;

                    // 智能模式（仅独显）跳过 Intel OpenVINO 插件，避免把 ~250MB 核显 OpenCL 编译器拉入常驻内存
                    if (!allowIntegrated && ep.Name.Contains("OpenVINO", StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info("HwAccel", $"智能模式跳过核显插件: {ep.Name}");
                        continue;
                    }

                    names.Add(ep.Name);
                    if (_registeredEpNames.Contains(ep.Name)) continue;

                    try
                    {
                        ortEnv.RegisterExecutionProviderLibrary(ep.Name, ep.LibraryPath);
                        _registeredEpNames.Add(ep.Name);
                        Logger.Info("HwAccel", $"已动态注册 Windows ML 插件 EP: {ep.Name} ({ep.LibraryPath})");
                    }
                    catch (Exception ex)
                    {
                        _registeredEpNames.Add(ep.Name);
                        Logger.Info("HwAccel", $"EP {ep.Name} 注册跳过或已存在: {ex.Message}");
                    }
                }
            }

            if (names.Count > 0)
                return $"已就绪 {names.Count} 个 Windows ML 加速插件：{string.Join("、", names)}";

            return GetHardwareSummary(ModeAuto);
        }
        catch (Exception ex)
        {
            Logger.Warn("HwAccel", $"Windows ML Catalog 调用失败: {ex.Message}");
            return $"Windows ML 不可用（{ex.Message}），已自动使用内置 CPU/CUDA 路径";
        }
    }

    /// <summary>构建内存友好的 CPU 会话选项：关闭动态尺寸 OCR 易无限膨胀的 EnableMemoryPattern，保持 Arena 满血速度。</summary>
    public static SessionOptions CreateCpuSessionOptions(int cpuThreads)
    {
        var opt = RapidOcr.GetDefaultSessionOptions(cpuThreads);
        opt.EnableCpuMemArena = true;
        opt.EnableMemoryPattern = false;
        return opt;
    }

    /// <summary>
    /// 按用户选择的加速策略构建 ONNX SessionOptions：
    /// 任何 GPU 初始化异常均自动回退到原生多线程 CPU，确保 100% 稳定。
    /// </summary>
    public SessionOptions CreateSessionOptions(string? accelMode, int cpuThreads, out bool usingGpu, out string activeBackend)
    {
        string mode = NormalizeMode(accelMode);
        usingGpu = false;
        activeBackend = "CPU";

        if (mode == ModeCpu)
            return CreateCpuSessionOptions(cpuThreads);

        try
        {
            var env = OrtEnv.Instance();

            // 1. 优先尝试 ONNX Runtime 1.29 插件式 GPU 设备（由 Windows ML 注册的 TensorRT-RTX / OpenVINO / AMD / WebGPU 等）
            var gpuEpDevices = FindCandidateGpuEpDevices(env, allowIntegrated: mode == ModeGpu);
            if (gpuEpDevices.Count > 0)
            {
                var opt = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                opt.AppendExecutionProvider(env, gpuEpDevices, new Dictionary<string, string>());
                usingGpu = true;
                activeBackend = ShortenEpName(gpuEpDevices[0].EpName);
                Logger.Info("HwAccel", $"启用插件式 GPU 加速: {gpuEpDevices[0].EpName} (Vendor={gpuEpDevices[0].HardwareDevice.Vendor})");
                return opt;
            }

            // 2. 兜底检测内置 CUDA / DirectML Provider（若用户环境中已存在对应原生库）
            var available = env.GetAvailableProviders() ?? Array.Empty<string>();
            if (available.Contains("CUDAExecutionProvider", StringComparer.OrdinalIgnoreCase))
            {
                var opt = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                opt.AppendExecutionProvider_CUDA(0);
                usingGpu = true;
                activeBackend = "CUDA";
                Logger.Info("HwAccel", "启用内置 CUDA GPU 加速");
                return opt;
            }

            if (available.Contains("DmlExecutionProvider", StringComparer.OrdinalIgnoreCase)
                && (mode == ModeGpu || HasDiscreteGpuDevice(env)))
            {
                var opt = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                opt.AppendExecutionProvider_DML(0);
                usingGpu = true;
                activeBackend = "DirectML";
                Logger.Info("HwAccel", "启用内置 DirectML GPU 加速");
                return opt;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("HwAccel", $"GPU 加速初始化失败，已自动回退 CPU: {ex.Message}");
        }

        return CreateCpuSessionOptions(cpuThreads);
    }

    /// <summary>生成控制中心展示的本机显卡与可用加速后端诊断摘要。</summary>
    public string GetHardwareSummary(string? accelMode)
    {
        string mode = NormalizeMode(accelMode);
        try
        {
            var env = OrtEnv.Instance();
            var hwDevices = env.GetHardwareDevices() ?? Array.Empty<OrtHardwareDevice>();
            var gpus = hwDevices
                .Where(d => d.Type == OrtHardwareDeviceType.GPU && d.VendorId != VendorMicrosoft)
                .ToList();

            string gpuDesc;
            if (gpus.Count == 0)
            {
                gpuDesc = "未检测到可用 GPU（当前为纯 CPU 环境）";
            }
            else
            {
                var parts = gpus.Select(g =>
                {
                    string? discrete = TryGetMeta(g.Metadata, "discrete");
                    string tag = IsDiscreteGpuVendor(g.VendorId, discrete) ? "独显" : "核显";
                    return $"{FormatVendorName(g.VendorId, g.Vendor)}({tag})";
                }).Distinct();
                gpuDesc = $"检测到硬件：{string.Join(" / ", parts)}";
            }

            var gpuEps = FindCandidateGpuEpDevices(env, allowIntegrated: true);
            string epDesc = gpuEps.Count > 0
                ? $"已就绪 GPU 后端：{string.Join("、", gpuEps.Select(e => ShortenEpName(e.EpName)).Distinct())}"
                : "暂未就绪 GPU 插件（有独显时可点右侧按钮一键准备，或直接走 CPU）";

            string routeHint = mode switch
            {
                ModeCpu => "当前策略：仅 CPU",
                ModeGpu => gpuEps.Count > 0 ? "当前策略：优先 GPU" : "当前策略：优先 GPU（暂无可用插件，自动回退 CPU）",
                _ => FindCandidateGpuEpDevices(env, allowIntegrated: false).Count > 0
                    ? "当前策略：智能（将自动使用独显 GPU）"
                    : "当前策略：智能（无独显或未就绪插件，自动走高速多线程 CPU）",
            };

            return $"{gpuDesc} · {epDesc} · {routeHint}";
        }
        catch (Exception ex)
        {
            return $"硬件探测回退 CPU 模式（{ex.Message}）";
        }
    }

    private static List<OrtEpDevice> FindCandidateGpuEpDevices(OrtEnv env, bool allowIntegrated)
    {
        var result = new List<OrtEpDevice>();
        var epDevices = env.GetEpDevices();
        if (epDevices == null || epDevices.Count == 0) return result;

        // 先挑独显 GPU EP
        foreach (var d in epDevices)
        {
            if (d.HardwareDevice.Type != OrtHardwareDeviceType.GPU) continue;
            if (d.HardwareDevice.VendorId == VendorMicrosoft) continue;
            if (string.Equals(d.EpName, "CPUExecutionProvider", StringComparison.OrdinalIgnoreCase)) continue;

            string? discrete = TryGetMeta(d.HardwareDevice.Metadata, "discrete");
            if (IsDiscreteGpuVendor(d.HardwareDevice.VendorId, discrete))
                result.Add(d);
        }

        if (result.Count > 0) return [result[0]];

        // 若允许核显（用户显式选 gpu 模式），再选取非软件渲染的 GPU EP
        if (allowIntegrated)
        {
            foreach (var d in epDevices)
            {
                if (d.HardwareDevice.Type != OrtHardwareDeviceType.GPU) continue;
                if (d.HardwareDevice.VendorId == VendorMicrosoft) continue;
                if (string.Equals(d.EpName, "CPUExecutionProvider", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(d);
                break;
            }
        }

        return result;
    }

    private static bool HasDiscreteGpuDevice(OrtEnv env)
    {
        var hwDevices = env.GetHardwareDevices();
        if (hwDevices == null) return false;
        foreach (var d in hwDevices)
        {
            if (d.Type != OrtHardwareDeviceType.GPU) continue;
            string? discrete = TryGetMeta(d.Metadata, "discrete");
            if (IsDiscreteGpuVendor(d.VendorId, discrete)) return true;
        }
        return false;
    }

    private static string? TryGetMeta(OrtKeyValuePairs? meta, string key)
    {
        if (meta == null) return null;
        try
        {
            return meta.Entries.TryGetValue(key, out var val) ? val : null;
        }
        catch
        {
            return null;
        }
    }

    public static string ShortenEpName(string? epName)
    {
        if (string.IsNullOrWhiteSpace(epName)) return "GPU";
        return epName
            .Replace("ExecutionProvider", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }
}
