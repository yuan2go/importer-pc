# 内置驱动、组件与业务接入

工作站在构建时选择业务模型和依赖。`ParcelAssembly.CreateCapabilityRegistry()` 从模块清单构造注册表。驱动根据 `DriverId` 查找，组件与其他设备根据 `ImplementationId` 查找。模块和提供者身份必须唯一，配置随后核对类型、版本和合同。[四层架构](../design/framework.md) · [注册契约](../../src/Ipc.Assembly/CapabilityRegistry.cs)

1. **驱动**实现类型化设备端口和提供者。相机用 `IBuiltInReaderProvider` 声明发现、身份校验及租约，其他设备用 `IBuiltInDeviceProvider` 返回对应端口。用一个 `ICapabilityModule` 聚合本驱动的提供者，在装配根登记项目引用和模块。[海康驱动](../../src/Ipc.Assembly/BuiltInHikrobotReaderProvider.cs)
2. **组件**实现上位机协议适配器、参数定义和 `IBuiltInIntegrationProvider`。在独立模块中登记提供者。协议响应、已冻结请求和设备状态遵循现有接口的身份及版本守卫。[RCS 组件](../../src/Ipc.Assembly/BuiltInSportmasterRcsProvider.cs)
3. **业务模型**从 `FlowDefinition` 声明角色、运行规则和所需端口，为业务桌面提供 `BusinessDesktopProfile`、页面工厂和主题。通过 `BusinessModule` 选择装配，在产品目录声明部署能力。用同一应用实例服务页面，在合成环境核验角色组合、WPF 主题以及重新启动后的持久化结果。[合成装配验证](../../tests/Ipc.Application.Verification/MultiBusinessComposition.cs)

`HikrobotMvsDriverModule` 装配海康驱动，`SportmasterRcsComponentModule` 装配 RCS，`ReferenceCapabilitiesModule` 提供手工输入、TCP、称重、登录、取图、上传、PLC 和 WCS 的合成验证端口。生产仍核验实际设备和管理权限。

新配置和启动校验拒绝外置插件包引用，原配置和历史冻结请求继续保留。设备资源释放及跨实例文件租约由对应提供者或运行所有者收口。
