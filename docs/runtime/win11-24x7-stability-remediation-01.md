# SM 长稳采集与完整备份分析

当前仅支持配置 schema3 和 DB14；不提供旧格式迁移或离线接续。同格式覆盖更新保留数据；非当前格式的开发更新须明确选择卸载清理后重新安装，非当前格式在写入前拒绝，原 DB/WAL、配置、原请求、回执和永久编号在未明确选择删除前保持原件，不手改格式号或哈希。

## 运行和维护边界

相机帧、观察、持久输入接收与处置、实际放置、RCS 请求意图、发送预登记、原始回执和外部接受是不同事实。SM 同次放置只请求一次；重复观察可以合并，不按相同条码推断同一件。人工键盘/PDA 独立准入；RCS 离线暂停自动识码并保留预览。新站默认海康原生识码，已有站点保留已保存路线。运维工具打开、登录与切页不暂停生产，明确进入设备调试才暂停整站自动供包、识码及人工提交；读取与发送各自显式执行，退出、断连及异常按原会话收口。

Unknown 保留原请求、原目标、原报文及尝试，不盲重发。确认离位且调用及回执责任收口后进入历史，不占当前放置。新请求默认由 RCS 分配格口，也可按左右位共用设置指定格口；Application 自动持久分配请求编号，重启不复用；不配置编号范围。永久编号所有权及原始回执不能通过清理、恢复或新建目录绕过。

业务库、原请求及已登记的持久回执必须保留。历史原件缺失时，核对原请求和外部证据可以解除本位目标责任，缺失事实仍在。不得为了分析通过而补造回执、清空未决责任或修改哈希。

当前发行版没有整库备份生成、计划备份或还原入口。本文的核验只读取已有的完整离线证据集，不执行清理前自动备份。现场开始长稳前，先确认有经批准的完整证据来源、足够的存储空间和同源核验程序。如果无法提供完整集，应记录缺项，不能将活动库直接传给分析器。配置恢复见[实施手册](../operator/implementation-guide.md)。

## PR 短测和现场预检

在 Windows 的 D 盘源码目录执行以下命令。两个 Release 工程必须来自同一提交。使用测试程序集生成独立的模拟站、采集窗口和真实 DB14 回执。测试生成器不接受外部数据库。

```powershell
. ./scripts/project-environment.ps1
$env:IPC_VERIFICATION_WITHOUT_VENDOR_RUNTIME = '1'
dotnet build src/Ipc.Assembly -c Release -p:BusinessModule=Sportmaster -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw 'CLI 构建失败' }
dotnet build tests/Ipc.Application.Verification -c Release -p:BusinessModule=Sportmaster -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw '验证程序集构建失败' }
python -B -X utf8 scripts/industrial_ci.py qualification-preflight
if ($LASTEXITCODE) { throw '长稳预检失败' }
```

只复核分析链时，构建后执行 `python -B -X utf8 -m unittest discover -s scripts -p test_qualification_cli_contract.py -v`。该用例调用实际的 `analyze` 和 `Ipc.Assembly.dll`。成功路径要求一次发起、一次原件落盘和只读分析报告。缺件、格式损坏、哈希或来源不符、活动侧文件及未知动作都必须失败。测试还比较核验前后的文件集合、内容和修改时间。

预检通过只表明这些入口和短测结果符合约定。24 或 72 小时现场采集按独立计划运行，不得把预检用时计入现场时长。

## 采集

复制[计划模板](../../config/stability-target-plan.example.json)到 D 盘，填写实际来源提交、硬件、Windows完整版本、SDK/RCS组合、阈值、磁盘与证据预算。工具不启动或控制设备，不拼接重启前后的运行实例。正常段、故障注入和各次重启分别用新目录。

```powershell
. ./scripts/project-environment.ps1
python scripts/stability-qualification.py collect --plan D:/stability/plan.json --release D:/releases/固定候选 --progress D:/data/Simulation/站标识/sportmaster/runtime-progress.json --output D:/stability/新24h目录
```

`--smoke-seconds 30` 永远标记为 `SMOKE_ONLY`。正常段默认预热900秒、连续24小时；72小时按现场计划另行执行。计划里的输入速率是 Application 接收速率，不是相机帧率、物理件数或新请求速率。真实相机连续观察的节拍与回环合成负载不同，不能沿用合成输入目标作为现场漏件率。

采集保留 PID、RuntimeId、SourceCommit、实际单调时长、资源、UI探针和后台任务进度。进程退出、身份改变、采集间隙、时钟异常及监督过期分别留缺项。软件停止等待真正的SDK和后台任务退出；超时只取消等待，不伪报资源已释放，也不清除 Unknown。Windows电源、更新、网卡和SDK组合须在目标机单独验证。

## 完整离线分析

只使用已封存的数据库和同路径加 `.recovery` 后缀的原件目录，例如 `完整备份.db.recovery`。沿用既有 `COMPLETED.json`，记录 `Application`、`Database`、`DatabaseHash`、`Files`、`At` 和 `Recovery`。文件清单采用相对路径及 SHA-256，包含 `configuration.json` 和全部随附原件。禁止修改现场清单来迁就核验。

核验程序使用同源发布介质的 `desktop/Ipc.Assembly.exe`，开发可用同源 Release 的 `Ipc.Assembly.dll`。程序以 SQLite 不可变只读模式检查实际 DB14 结构、迁移基线、完整性、配置身份、原件清单和数据库引用的回执及图像。出现 WAL、SHM、回滚日志、未完成交付、删除中标记或未封存的回执时拒绝核验。保留全部证据并核对来源，禁止手删侧文件。

可先单独运行 `dotnet src/Ipc.Assembly/bin/Release/net10.0/Ipc.Assembly.dll --action verify-analysis-backup --file D:/backups/完整备份.db`。成功时退出 0，并输出 `BackupVerified`、来源提交、DB 版本、数据库和清单哈希及最低剩余空间。证据拒绝返回非零及 `BackupRefused`。未知动作返回非零及 `UnsupportedAction`。分析器在读取前后各调用一次核验程序，要求来源提交与采集记录一致，且两次结果相同。输出应放在采集目录和证据集以外。

新采集的 `identity.json` 还保存发布清单中已核验的 `desktop/Ipc.Assembly.dll` 的 `VerifierSha256`。分析必须使用这一份 DLL 或配套的 EXE。即使来源提交相同，文件哈希不同也会拒绝。旧采集未保存该字段时只能比对来源提交，不能据此声称已核验原始二进制。

```powershell
python scripts/stability-qualification.py analyze --collection D:/stability/新24h目录 --database D:/backups/完整备份.db --verifier D:/releases/固定候选/desktop/Ipc.Assembly.exe --output D:/stability/分析.json
```

没有独立来源证据时报告 `NOT_RECONCILED`；实际放置数、外部RCS接收请求/响应数及正确率为未知，不补零。分别读取相机输入账、持久人工命令及其审计、轮次、作业、冻结请求和原始回执，按 RuntimeId、RoundId、CommandId、OperationId 和 RequestId 关联，不按条码猜配。没有相机输入的纯人工窗口仍可有合法业务；身份或时钟证据缺失时明确列入 MissingAssociations，不补造关联。

`BusinessEventsInWindow` 分别计相机接收/处置、人工命令接纳/决策、轮次开始/结束、请求准备、首次尝试、调用完成、原始回执落盘及结果应用，各用自己的实际发生时间入窗。窗口前准备、窗口内完成的调用计本窗完成；窗口内准备、窗后收到的回执不计本窗完成。`*-business-events.jsonl` 标明 WindowEvent、CrossWindowContext 和 TimeEvidenceMissing；Snapshot 字段只描述备份时最终状态。旧记录缺发送尝试的运行/时钟证据时，SendAttemptsInWindow 为未知，保留已知事实和缺项；不能从最终 Attempts 倒推出本窗发送数。

正常端口调用的起止和单调耗时记在现有回执审计事务中；没有回包的本地调用也单独留证。原始回包保持原件，LocalClockEvidence 仍只用于原有时钟回拨证明，不把它当作所有调用必有的计时字段。RCS耗时只统计有同一原请求、运行和本窗完成证据的实际端口调用；轮次耗时来自同轮单调记录，缺失仍为未知。清理造成明细缺项时不从统计汇总补配；输入完成不等于RCS或物理完成。

现有回环发生器每个位置使用唯一合成条码时，可明确增加 `--source-kind loopback-unique-code --source-events D:/stability/source-events.jsonl`，输出仅为 `SYNTHETIC_LOOPBACK_ONLY`。socket 写出不等于应用接收；缺失、重复、未写出、未处置及窗口边界差异单列。真实标签、同码重放和实际相机不能套用此关联。

排队、处理和 UI 各自统计。输入排队加处理的 P95/P99 是逐条相加后再排序，仍不等于曝光至格口显示；阶段 P95 不相加。相机主机交付至格口结果的同观察端到端统计见[双相机性能](../design/sm-dual-camera-performance.md)，MVID 调用耗时包含等待图像。

输出新文件，不覆盖先前分析。容量、路径、格式、原件哈希或关联身份校验失败时不发布成功报告。成功报告始终为 `ANALYZED_REVIEW_REQUIRED`，保留采集状态、来源提交、运行实例、实际时长及缺项，资格字段为 `NOT_GRANTED`。烟测、合成验证及重启分段不能累计为连续 24 或 72 小时现场运行。

历史保管仍有轮次身份，但作业或冻结请求明细已移除、无法核对发送时，`SendAttemptsInWindow` 必须为未知，并列出缺失身份；不能因可枚举请求为空报告为0。图片采集/上传的尝试审计属于各自阶段，不混入 RCS 尝试或误报为 RCS 缺项。

当前任务不执行真实24/72小时测试。编译、本机测试、CI、Windows实机、真实SDK、客户RCS与现场长稳分别报告，未运行明确标注。

## 资源趋势与校准证据

采集保留每位持久人工命令和相机输入的独立增量，再报告两者之和；这是输入事件率，不能当作包裹、请求或物理完成率。人工计数缺失或回退不补零。长稳快照省略重复的 `Flow.Recent` 和相机最近逐帧数组，保留累计计数及省略范围，详细短窗仍用既有双相机性能工具，业务完整关联仍以核验备份为准。

`ResourceTrends` 逐指标列出起止、最小/最大、变化率、实际采样数及缺失数：进程私有内存/工作集、线程/句柄、CPU、SQLite/WAL字节，受管理执行、首次尝试前等待、阶段所有者及保留辅助任务，RCS本地容量/占用/发送/左右等待，诊断写入/队列/丢弃及相机原图池/原生帧所有权。缺采样保留未知，不用趋势自动签发“无泄漏”。诊断 `WrittenBytes` 是当前日志工作者实际追加的 UTF8 字节累计，不等于轮替后文件总大小；辅助任务数量可含等待维护回收的已完成任务，不等于真实在途。

`CameraStates` 分设备统计会话变化、健康采样、已校准/未校准及未知在位；模型明细保留参考哈希、尺寸、稳定跨度、曝光和差异。重连后必须重新校准，未校准不算全自动。RCS `RemoteConfirmed/RemoteValidUntil` 来自实际心跳响应，不因读取快照续期；本地发送许可、发送中计数都不能当作远端已接收，也不推算 TCP 连接数量。

`sm-dispatch-resources` 在真实回环 HTTP 拥塞、取消与停止之外，执行100轮左右交替的持久人工提交，采样进程和实际所有权并核对一轮一请求及最终排空，产物 `send-resource-load.json` 明确是合成短测且回环端与应用同进程。它没有模拟相机/PDA/客户 RCS，也不证明24/72小时内存、句柄或现场节拍稳定。相机原图池满时保留已解码未交付输入的受控故障另由 `mvid-reader` 核验。
