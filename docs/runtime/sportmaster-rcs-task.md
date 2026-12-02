# Sportmaster内置RCS

SM 装配内置 RCS、海康原生识码和 MVS 软件读码。内置实现仍检查配置、目标、原请求、机器身份、管理权限和安装完整性。[框架](../design/framework.md)规定所有权，[MVS](mvs-software-reader-01.md)规定采集来源。

在四类参数共用候选中配置仓ID、生产线ID、供包台编号、真实RCS地址与超时。供包台编号统一用于取格口与心跳，每台相机的唯一相机编码也由同一配置供两条路径使用。RCS地址为空为待配置，不提供“稍后配置”勾选；有地址须完整校验。保存由Application阻断新准入并有界等待在途，资源成功才确认Effective。

每轮相机/PDA/键盘共用一次首次取格口调用，RCS把每次新提交作为独立包裹，不能依赖远端去重；同码的新轮允许。可信移出立即结束当前轮次，不等待原请求；准备但未尝试的请求不再发送，已尝试的仅按原记录收尾。SM无PLC下发。请求、发送尝试、原始回包、接收提交及业务接受分别持久化；超时和Unknown保留原请求/报文/目标，不盲重发。确认离位且实际调用结束、回执已持久化或明确无回包后，Unknown 进入历史保管。原请求可从“记录”核对，后续新配置和新作业按各自守卫执行。心跳独立于取格口，不把心跳成功当作请求接受或相机就绪。具体外部字段、码值和响应解析以 `Ipc.Integrations.SportmasterRcs` 的当前合同实现及[心跳说明](rcs-heartbeat-01.md)、[超时说明](https://github.com/yuan2go/importer-pc/blob/a9eb0e808a80071bc7e097c46dac31fd5e23343e/docs/archive/runtime/rcs-timeout-errors-01.md)为准，本轮不修改外部协议。

SM 不配置请求编号范围，不提供本地模拟连接方式。左右位共用格口分配方式，默认普通取格口（specifiedChute=false、chuteCode=null）；选择指定格口时须填写完整编码，新请求发送布尔 true 和字符串编码，以 RCS 实际返回格口为准。协议 requestId 由 Application 在冻结请求前按 Unix 微秒时间及永久编号下限分配，不受 10000 上限限制。原请求的编号所有权、报文哈希、目标和 Unknown 守卫继续有效；旧冻结报文仅按原事实校验，保存新配置时清除废弃字段，不重写历史请求。RCS 地址仍须明确填写，独立测试服务器不是产品中的模拟提供者。

合成验证入口：`--sm-automatic-rcs`、`--sportmaster-rcs`、`--rcs-heartbeat`、`--rcs-timeout-errors`、`--mvs-software-flow`。它们使用真实HTTP/SQLite边界及合成结果，不代表客户RCS或现场通过。装配根通过 SportmasterRcsComponentModule 注册内置 RCS。

原安装/签署指导及证据见原字节归档。

轮次结束不取消已开始的原请求；发送尝试前再次核验轮次，未开始的旧轮不再外呼。晚到结果仅入原记录。见[轮次生命周期](../design/sm-parcel-rounds.md)。
