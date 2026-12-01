# Application 构建、配置与运行

工作站以 Sportmaster 为当前装配。`BusinessModule` 选择构建入口。`FlowDefinition` 持有流程和拓扑，`BusinessDesktopProfile` 声明所需页面及主题。一个运行中的业务实例服务全部页面。[四层架构](../design/framework.md) · [内置模块接入](../extensions/developer-guide.md)

Windows 开发先加载 `. ./scripts/project-environment.ps1`。SDK 使用 `global.json` 的版本，依赖按锁文件还原。

```powershell
dotnet build src/Ipc.Desktop -p:BusinessModule=Sportmaster -p:RestoreLockedMode=true -m:1 -nr:false
dotnet build tests/Ipc.Application.Verification -p:RestoreLockedMode=true -m:1 -nr:false
dotnet tests/Ipc.Application.Verification/bin/Debug/net10.0/Ipc.Application.Verification.dll . --multi-business-composition
```

默认 `schema3` 配置在 `config/sportmaster/business.json`。SM 左右各有设备与投递位，RCS 请求、冻结身份和结果独立归属。配置使用完整候选及 CAS 修订，经真实资源检查后进入 Effective 或 Pending。生产准入核验部署和授权、相机身份、RCS 绑定及资源持有。旧外置包引用在配置或启动时明确拒绝。

合成业务验证说明同一基座可以组合相机、称重、登录和 PLC，并在重启后读取原业务事实。多主题测试使用独立合成主题和同一窗口。真实设备与现场协议单独验收。[拓扑与角色](../design/application-architecture-22.md) · [运行入门](getting-started.md)

数据保持 DB14，读写使用原 SQLite 事务、配置修订与冻结请求。备份恢复、离线维护及清理参照[生命周期操作](lifecycle-ux-current-guidance-01.md)。软件暂停不是安全急停。
