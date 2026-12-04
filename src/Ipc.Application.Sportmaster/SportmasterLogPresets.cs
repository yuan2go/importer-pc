using Ipc.Application.Contracts;

namespace Ipc.Application.Sportmaster;

public static class SportmasterLogPresets
{
    public static string[] KeyEventSources { get; } =
    [
        "相机调试", "RCS请求", "RCS结果", "RCS心跳", "相机识码", "扫码与准入", "扫码节奏", "相机通信", "设备通信",
        "参数", "管理模式", "管理中心", "供包状态", "原图留档", "作业页面", "投递位启停", "作业", "存储", "业务控制"
    ];

    public static IReadOnlyList<SoftwareLogPreset> All { get; } =
    [
        new("RecentErrors", 15, ["Error", "Warning"], []),
        new("RcsFaults", 60, [],
        [
            new() { Sources = ["RCS", "RCS请求", "RCS结果", "RCS心跳", "WCS"], EventCodes =
                ["RCS_REQUEST_TIMEOUT", "RcsRequestTimeout", "RcsRequestRejected", "OutcomeUnknown", "WcsRejected"] },
            new() { KeywordGroups = [["RCS", "WCS"], ["timeout", "timed out", "reject", "unknown", "超时", "拒绝", "拒收"]] }
        ]),
        new("CameraDrops", 60, [],
        [
            new() { Sources = ["相机通信", "相机调试", "Camera", "Hikrobot", "MVID"], EventCodes =
                ["CameraDisconnected", "CameraOffline", "CameraReconnectFailed", "相机自动重连", "相机自动重连失败"] },
            new() { KeywordGroups = [["camera", "hikrobot", "MVID", "MVS", "相机"],
                ["disconnect", "offline", "reconnect", "断线", "断开", "离线", "重连"]] }
        ])
    ];
}
