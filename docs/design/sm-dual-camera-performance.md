# 双相机读码性能测量

2026-11-03 的原测量基于 main `38cb7dc0` 开发，交付整合至 `90d6fdc9`。原测量用合成数据验证内置 MVS 采图、进程内软件解码和内置 RCS。当前新站默认 MVID 原生识码，两种路线的计时边界见下文。[连续供包契约](sm-continuous-induction-closure-01.md)

## 真实海康相机与隔离 RCS 的空盘阈值对照

实验基线为 2026-11-29 核对的 `main` `60da94a4036ab8252274eecf6e78e164d7413a3f`，包含 11 月 26 日合并的 PR #292（`dc2f287d`）。PR 的节拍数据来自合成相机、回放和本机回环 RCS。以下是真机实验设计，实测栏待填。[PR #292](https://github.com/yuan2go/importer-pc/pull/292) · [main 来源提交](https://github.com/yuan2go/importer-pc/commit/60da94a4036ab8252274eecf6e78e164d7413a3f)

### 环境与换档

1. 使用同一个 SM 1.0.0 测试构建、专用 Windows 工控机、两台独占的真实海康相机及实体托盘。测试站点、左右 `bcrCode`、数据根、配置账、RCS 目标全部独立。网络只允许到专用相机和隔离 RCS，优先使用同机回环端点。开机前核对安装身份、目标地址及设备 IP/序列号，现场只用合成条码。沿用正式供包页和内置 RCS HTTP 客户端。[测试实例隔离](https://github.com/yuan2go/importer-pc/blob/60da94a4036ab8252274eecf6e78e164d7413a3f/docs/design/sm-test-instance-isolation.md)
2. 主实验两位都使用 MVID 原生识码，固定放稳 150 ms、配置心跳 500 ms、取格口总期限 1000 ms，并固定曝光、视野、光源、托盘、码制与过滤、图像保留策略、批次及操作员安排。上述是实验目标；开测前核对 Effective 值。如现场另需验证 MVS＋ZXing-C++，同矩阵独立记录。接单后满足已有可信车号且配置心跳大于 250 ms 时，按 250 ms 探测，最长 2500 ms。心跳仍单在途，响应预算 3000 ms；250 ms 是调度间隔。
3. 经授权的实施人员只在测试实例用独立运维工具的专业参数，将左右驱动的「空托盘移除确认」`presence.empty-ms` 同时设成当档 300、500 或 800 ms。每次换档先清空托盘、等待调用与回执收口，再走正常保存和生效流程。记录配置修订与每位生效值，确认 Pending 已生效；有可用证据时交叉核对 `TaughtMono8-v1` 的 `emptyMs`。会话重建、重连或图像尺寸变化后重新校准，记录相机会话与参考哈希。显式校准各档均保持至少 3 帧、连续 800 ms，运行判空各档均保持至少 3 帧和该档连续时间。换档或会话发生变化的区间留在原始记录，另开测量块。校准、状态核对完成后退出设备调试，再从作业页自动供包。[连续供包契约](sm-continuous-induction-closure-01.md)
4. 预排六个区组，每个区组走完三档。顺序用 `300→500→800`、`500→800→300`、`800→300→500`、`800→500→300`、`500→300→800`、`300→800→500`。每档先在真实空盘和正常慢速供包下预热至少 30 秒，核对左右心跳有效，再用同样的随机种子、包裹和提示间隔执行。单边负载时另一位仍在线、保持空盘；双边由两人按同一节拍提示操作，记录实际时差。左右镜像重复并轮换操作员。

### 隔离 RCS 场景

在每个场景开始前冻结服务端脚本版本、规则和随机种子。以下动作按 `bcrCode` 与本轮步骤匹配，记录 HTTP 实际收件的 `requestId`、请求次数、原报文哈希、绑定车辆、服务端收件/绑定/实际换车/回包时间、任务和格口。车号变化按预定时刻或显式释放信号生效，普通心跳持续答复。以协议原编号、命令、index 和站点/相机编码生成匹配回包。每位的延迟只施加于指定取格口响应，服务端可并行接收另一位取格口与心跳。[取格口协议](sportmaster-rcs-task.md) · [心跳协议](../runtime/rcs-heartbeat-01.md)

| 场景档 | 隔离 RCS 行为 |
| --- | --- |
| 同车 | A 保持 IDLE。每个新的合法请求分别接单、分配可核对的任务与格口。也单跑 `success=false` 且带固定业务消息的拒绝支路，仍留 A。 |
| 快速换车 | 原请求绑定 A 后，按预定触发分别发布 B 和再次到位的 A。B 至少被一次有效心跳确认后再发布 A。每次真实到位以台账记时，用空盘较早和换车较早两种顺序。 |
| 慢回包 | 基准应答 20～50 ms。指定一位原请求先绑定旧车，回包延至 650～850 ms，仍在总预算内时返回原有效成功。另将指定原回包延至至少 2000 ms，使客户端进入 Unknown；服务端保留真实绑定证据，另一位和心跳继续基准响应。手动延迟时以实际 RCS 端时间为准。 |

可用仓库的本机模拟器跑冒烟、接单带换车、同车业务拒绝，以及全服务超时负例。测试实例经授权使用其 `endpoint.json` 中的端点，服务只监听 `127.0.0.1`。默认 `assigned` 会随接单推进车辆。需要其他模式时，在该模拟器私有目录的 `mode.json` 使用 `{"mode":"reject"}` 留车，或使用 `{"mode":"timeout"}` 延迟全部响应，包括心跳。正式对照中的同车接单、定时 A→B→A、按位有限延迟须由隔离 RCS 提供上述能力并在预跑时验明。某场景档不可用时，该项填「待测」，其他已完成项独立报告。仓库模拟器会按请求编号去重，统计重复 HTTP 时须查逐次收件记录，库中唯一键与 `uniqueAssignments` 无法给出传输次数。[本机模拟器](../../scripts/rcs-local-simulator.py) · [模拟器回归](../../scripts/test_rcs_local_simulator.py)

```powershell
# 在已核对来源的测试源码目录运行，使用一个全新的私有 D 盘目录
python ./scripts/rcs-local-simulator.py --port 18848 --data-root D:/IPC-Induction/smoke-01/rcs
# 从另一窗口只读核对本机模拟服务身份
Invoke-RestMethod http://127.0.0.1:18848/status
```

### 实物操作矩阵

先给两个实体包裹贴肉眼可见、位于读码视野外的不同试件号 `P1/P2`，在读码面贴相同测试条码。轮换一维码、二维码以及小件、近托盘色、透明反光件；同一个场景的三档使用同一批。用 120 fps 或以上外部视频从侧面同时拍到两位托盘、试件号和同步提示。按视频标注首次实际放到位、动作结束、真实移出、短遮挡起止及下一件进入。按已录实际间隔分组，边界值落入计时误差范围时单列。每个重点子场景、每档、每侧目标 60 个完整机会，分布到六个区组；时间不足时写出实际样本量和缺项。成功保持的包裹要覆盖三秒展示到期。

| 场景 | 操作 | 逐件核对 |
| --- | --- | --- |
| 短暂遮挡、曝光变化 | P1 接单后一直留在托盘。遮住标签、让手或反光掠过关键区域，分别持续约 200、400、650 ms。加一组超过 800 ms 的偏暗/遮挡。移开遮挡后仍是 P1。另取少量实际帧间隔超过 500 ms、帧号缺口或会话中断的样本，缺少真实样本则用既有回归做补证。 | 实体始终在位，零可信移出、零重复请求。曝光无效、缺帧、断线或超过 500 ms 的帧间隔应打断旧的判空累计。无码、底码被过滤与 UI 复位均独立标注。 |
| 同车连续同码 | A 保持同一到位代次。P1 已接单或明确拒绝后完全取出，分别留空 `200±30`、`400±30`、`650±30`、`1000±50 ms`，放入实体 P2 并保持标签可见至少 2 s。另取三档各自阈值前后约 50 ms 的样本，按真实帧跨度解释边缘。加一组 P1 未离开、只翻动或重新露出同码的对照。 | 对有效且连续的空盘帧，200 ms 组各档通常均未确认，400 ms 组主要由 300 档确认，650 ms 组由 300/500 档确认，1000 ms 组应覆盖三档。逐次以首个有效空盘帧至确认帧的跨度和至少 3 帧为准。确认后 P2 有新 `RoundId`、放置代次和请求编号，车号/到位代次保持；未确认时应保持原放置约束。如需收尾，在结束观察窗口后留出充分的净空并记录。 |
| 快速换车 | P1 在 A 接单，撤下 P1 及 A。台架可手动交换标记 A/B 的试验托盘，发信号给隔离 RCS 切换车号。切换安排在接单后的不同探测相位，例如 0、60、125、190 ms，并做两种顺序，分别争取在 300 ms 视觉窗口内确认换车，以及在空盘已确认后才换车。B 至少有一次合法心跳后切回 A。新车辆上依次放 P2/P3，加入短间隔、相同条码和空车停留。 | A→B→A 三次到位代次，先到的有效边界结束旧轮一次。空车不新建包裹轮；上一个到位代次的帧、迟到识读和旧结束事件均不成为新件动作。按实际证据统计换车领先、判空领先及无法判序。 |
| 慢回包及迟到 | 等服务端证实收到 P1 原请求后取下 P1，在原结果未确认期间提供 P2；通过先换车的分支保证三档都能做「旧轮已结束、原结果仍未返回」，同车支路只在确实已判空后记入该分母。另一位同时上件。一次回包在期限内有效，另一次在期限后抵达。 | 有效原结果按原轮和原请求收口，随后本位才可发送合格新件，旧结果不覆盖新件。超时保留 Unknown，取件、换车、有效新心跳和归档后仍保持本位发送围栏。另一位正常提交。恢复试验用隔离 RCS 原绑定/取消证据，等该位调用、回执、停用与撤车合法收口后在运维核对原请求，记录恢复回执，再放一件全新试件。 |
| 双工位并发与节拍 | 在左右单边各跑一次同等脚本，再双边同码同时投放及错峰投放。同步组两位实际放下相差 ≤50 ms，错峰中心为 150～250 ms。左右互换慢回包和先换车。每档每种负载各做 3 个 300 秒测量窗，三档沿用同一输入时间表和场景混合比例。 | 独立核对每一位的 `bcrCode`、车号、到位代次、轮次、请求、格口和回执。本位慢回包时对侧的心跳与取格口继续，左右同码分别一次。节拍测量窗采用已确认公共可用的 RCS 和存储，注入故障窗另计。 |

### 计时、证据与记录模板

- 在录像的起点、终点以及每个区组显示带主机 UTC 毫秒的同步提示，记录视频帧号和对应 UTC，估计视频量化、时钟偏差及漂移。RCS 端若独立主机另做时钟对齐，保存偏差证据。单进程阶段直接用 `RuntimeId` 内的单调毫秒；同一服务端的间隔用服务端单调时钟。测不到的曝光时刻、插帧、跨主机偏差和只有秒粒度的模拟器 `received` 字段都不用于毫秒级归因。建议对齐总误差不超过 25 ms，超过则对跨源间隔给区间或标缺证。
- 复用下方[采集命令](#三组可复现实验)的 `collect`、`analyze` 与[日志分析命令](#从现有日志分析扫码等待)的 `analyze-logs`。在测试数据根读取 `runtime-progress.json`，每档每区组用独立输出目录。结束后从独立运维日志中心导出完整时段，保留原 JSONL 或轮转文件，覆盖预热到最后一个回执收口。默认作业记录与独立录像同时保留。另行采集诊断原图时单开补证轮；正式节拍保持正常负载。
- 用原始 `包裹轮次/RoundStarted` 和 `RoundEnded` 找出 `TrustedRemoval` 与 `VehicleChanged`，补核 `TrayRemovalAfterDisplay` 等状态转换，显示到期单记。用 `RCS心跳/心跳实际响应` 的 `AttemptStartedAt`、`ReceivedAt`、完整性、协议核验、当前配置/控制版本、成员及车辆校验有效到位。用 `RCS请求/开始请求格口`、`RCS结果/取格口结果` 的 `RoundId`、`OperationId`、`RequestId` 和 `ProtocolRequestId` 与隔离 RCS 逐次收件关联。应用开始日志给出本地尝试，服务端收件才证明到达，结果日志及原回执证明本地收口。`analyze-logs` 的 `timeline.jsonl` 用于初筛，完整关联、心跳和车号保留在原日志。序号有缺口、结果截断、时间偏差过大或无法唯一配对时，标「缺证」并复跑，保留原记录。
- 逐件计时取「物理移出→`TrustedRemoval` 或经证实的同车资格恢复」「物理放稳→首次正确正式候选」「下一件放稳→首次真实取格口」「服务端实际换车→首个有效新车心跳」「本地首次尝试→完整有效回包/超时」「本次有效回包→原结果落盘」。有 `frames`/`spanMs` 的证据时另报「首个有效空盘帧→确认帧」；取件的物理时刻与首个有效空盘帧是两个时间点。无确认、迟到或被围栏阻止的样本保留在原分母，按原因单列，分位数写出有计时证据的 N。上一件回看和真实下一件资格分别记。
- 有效吞吐按测量窗内实际投放且在放稳后 3 秒内唯一、正确接单的实体件数 ÷ 测量分钟数。最后一件同样跟踪 3 秒，另记未接单、人工介入和试验尾部在途。固定输入时间表可先用 800 ms 做短预跑，选择一档三组均有充分净空的节奏和一档含 400/650 ms 净空间隔的紧节奏，冻结后才开始正式对照。分别输出左、右、双位合计件/分，同时列出实际投放速度。按场景、阈值、实际空盘间隔、位别和负载分层报告分母、P50/P95 与最大值。每层至少 100 个可计时样本时报告 P99。对照表使用同区组的差值，附区组范围或配对置信区间。

将下列三行表头分别复制到私有 D 盘，去掉行首的表名。实际 `RequestId` 和协议 64 位编号均按文本保存。视频按实体编号关联，重复提交时同一机会可有多条请求证据。

```text
区组：区组ID,阈值顺序,当前阈值ms,来源提交,安装身份,Effective修订,RuntimeId,左右DeviceId和bcrCode,左右相机会话和参考哈希,识码路线,放稳ms,配置心跳ms,取格口期限ms,RCS档和脚本哈希,包裹批次,光照与曝光,操作员,负载,测量窗起止UTC,时钟误差ms,原始证据路径
逐件：区组ID,机会ID,位别,场景,实体编号,同码配对编号,预期条码与格口,视频帧索引,放上UTC,放稳UTC,取下UTC,遮挡起止UTC,实际净空ms,有效空盘帧数,空盘跨度ms,资格恢复UTC,开始与结束日志序号,RoundId,结束原因,放置代次,车号,到位代次,相机会话,帧号,OperationId,RequestId,ProtocolRequestId,有效心跳编号,服务端收件次数与时刻,绑定车号,原响应与落盘时刻,格口与任务,结果或阻断原因,人工介入,证据状态
汇总：阈值ms,场景,净空区间ms,负载,位别,投放或挑战总数,可核对数,缺证数,正确接单数,误判空数,重复外呼数,漏接数,错位或错格数,围栏越权数,每分钟正确件数,物理取下至恢复P50及P95,换车确认P95,放稳至首次请求P95,对侧退化量,验收结论
```

### 验收与选择阈值

1. **正确性硬门槛。** 每档所有已核对机会中，实体仍在位被确认移出、同轮重复外呼、跨位/跨车/错格口/旧结果覆盖、发送围栏被绕过均须为 0。清晰、有效且留空充分的同车两件，在原结果已确认、且新件其他准入条件齐全时，应分别正确处理，合格机会内漏接须为 0。1000 ms 净空控制组如因真实帧间断或异常曝光未达到该档至少 3 帧与连续时间，应留证评估实际自动覆盖率。对同一到位下物理净空短于该档所需帧跨度的机会，报告短间隙覆盖损失和人工介入，仍检查守卫是否正确。记录观察零缺陷的样本数。若 60 次机会近似独立，0/60 的单侧 95% 二项上限约 4.9%。同一机台和操作员上的重复试验可能相关，结论限于本次样本。
2. **心跳与隔离硬门槛。** 用心跳尝试起点和响应或失败耗时，结合服务端逐次收件，检查实测心跳在途最大为 1。只认可身份、协议与版本均核验通过的车辆。记录有资格的接单后探测间隔、持续时长、终止原因以及换车确认延迟。无在途阻塞时应见到约 250 ms 的调度，固定车辆时核对最多 2500 ms 后恢复配置周期。慢回包和无资格场景按实际原因解释。Unknown 注入期间，另一侧全部合格输入仍应正确收到结果。共用 RCS 或存储出现故障的样本单列。
3. **效率门槛在开测前冻结。** 建议本轮以 800 ms 为对照，以配对区组的「物理取下→同车资格恢复」P95 缩短至少 100 ms，或双位正确件/分提高至少 5% 为有意义收益。双位同脚本下每位「放稳→首次真实取格口」P95 相比其单负载增量建议不超过 `max(50 ms, 单负载 P95 × 10%)`。这些是实验判定线，现场另有件/小时、最大尾延迟或允许失件率时，在采样前将其写入签核并共同判定。缺证、有效样本不足或区组结果互相矛盾时标「待测／收益未证实」。
4. **先判正确性，再比较效率。** 只有通过正确性、覆盖和证据门槛的档位进入效率对照。300 ms 若有明确收益且稳定通过，保留为实机候选。若在遮挡等同样条件下暴露误判，按同一规则审查 500、800 ms。可用档位仍无明确效率收益时，报告「未证实节拍改善」。选择结果只供测试评审，参数变更另行审批。真机与隔离 RCS 结论限于本实验设备、光线、包裹、输入节奏和响应脚本。

### 复用自动回归与回放

在相同来源的独立 Windows 源码目录运行以下已有验证。每个选择器单次进程，保留实际 PASS/FAIL、退出码和完整输出。`--mvs-presence` 验证连续帧、独立校准和参数读入，`--mvs-still-frames` 验证放稳与兜底，`--rcs-heartbeat` 验证可控时钟下的探测、成员与单在途，其余验证取件、车代次、慢回包和双位独立。

```powershell
. ./scripts/project-environment.ps1
$env:IPC_VERIFICATION_WITHOUT_VENDOR_RUNTIME = '1'
dotnet build tests/Ipc.Application.Verification/Ipc.Application.Verification.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Application Verification build failed' }
$verify = 'tests/Ipc.Application.Verification/bin/Release/net10.0/Ipc.Application.Verification.dll'
$checks = '--mvs-presence','--mvs-still-frames','--rcs-heartbeat','--sm-arrivals',
          '--sm-arrival-cameras-native','--sm-round-lifecycle','--sm-dispatch-resources','--rcs-timeout-errors'
foreach ($check in $checks) {
    dotnet $verify $PWD.Path $check
    if ($LASTEXITCODE -ne 0) { throw "Verification failed $check" }
}
```

边界争议应保留原始 Mono8 样本和人工标注。`--mvs-presence` 使用受控样本核验默认 300 ms 判定、帧间隔和重连。其他档位的现场复核使用相机原始证据。[采样说明](sm-parcel-rounds.md)

方案校对在上述 `main` 的独立 Windows 检出执行。Release 验证项目构建零警告、零错误，所列 8 组共输出 623 条 PASS，零失败。日志采集与分析脚本的 24 项和回环 RCS 的 6 项均通过。实机和隔离 RCS 矩阵尚未执行。

## 执行前

目标机需要 Python 3.10 或以上（仅标准库，不需要 pip 包），以及包含本包诊断字段的受控软件版本。脚本不会安装 Python 或软件。PR182/旧版本可采计数，但没有新逐帧/请求字段时会报告缺项，不能以 0 ms 代替。是否部署新版本由现场另行决定；本次未部署。

未来 SM 发布介质包含 `tools/dual-camera-performance.py` 和 `SM-DUAL-CAMERA-PERFORMANCE.md`；源码入口为 `scripts/dual-camera-performance.py`。单独分发此脚本及说明也可以。所有命令在普通 PowerShell 中运行，读权限不足就停止并按实际权限处理，不修改 ACL、不提权绕过生产守卫。

先在**实际数据根**找到该运行实例的文件。默认新站通常为：

```powershell
$progress = 'D:\ProgramData\ImporterPc\data\Production\station-01\sportmaster\runtime-progress.json'
$snapshot = Get-Content -LiteralPath $progress -Raw | ConvertFrom-Json
$snapshot.Progress | Select-Object At, ProcessId, RuntimeId, SourceVersion, SchemaVersion
$snapshot.Progress.Connections | Select-Object DeviceId, Epoch, Health
```

这里的 `DeviceId` 是采集实例 ID，不是物理序列号、IP 或 RCS 的 bcrCode。按实际生效配置确认左右映射，禁止只按枚举顺序猜左右。默认路径只是示例；文件不更新或不存在，先调查运行实例与权限。不要自动启动/重启业务或相机。检查磁盘余量，预留采集日志和分析库空间，数据全部留 D 盘、Git 外。

## 三组可复现实验

先记录实际版本、CPU/逻辑核数、内存、电源模式、相机分辨率/取帧设置、曝光、照明、码制多选、反色、软件筛选规则及 RCS 类型（本机模拟/客户接口）、请求超时与心跳间隔。曝光、焦距、速度是人工现场记录，本脚本不读写设备。实际软件码制与反色保留在快照 `Performance.DecoderConfiguration`；帧尺寸在逐帧记录中。驱动/SDK 时间戳尚未标定，不能把它换算为曝光到主机的延迟。

使用同一软件版本、同一参数、同批包裹和摆放/反光条件，分别安排左侧供包、右侧供包、双侧同时供包。`--scenario` 只标记实验，不启停相机，不改变任何一侧配置。若另一台相机仍采空托盘，也会占用采集/解码资源；如实记录该事实。需要“仅一个采集实例”对照时，由现场按已有授权手动安排独立实验，不能把左侧供包自动称为只运行一台相机。

以下 30 秒预热、300 秒测量、1 秒采样是可修改的实验安排，**不是性能合格线**。重复各组、轮换顺序并保持同等环境；每轮使用新目录。先人工按已授权操作使应用正常运行，再启动被动采集：

```powershell
$tool = 'D:\IPC-Perf-Tools\dual-camera-performance.py'
$left = '实际左采集DeviceId'
$right = '实际右采集DeviceId'
python $tool collect --progress $progress --left-device $left --right-device $right --scenario left --warmup 30 --duration 300 --interval 1 --max-mib 2048 --output D:\IPC-Perf\left-01
python $tool analyze --capture D:\IPC-Perf\left-01 --output D:\IPC-Perf\left-01-analysis

python $tool collect --progress $progress --left-device $left --right-device $right --scenario right --warmup 30 --duration 300 --interval 1 --max-mib 2048 --output D:\IPC-Perf\right-01
python $tool analyze --capture D:\IPC-Perf\right-01 --output D:\IPC-Perf\right-01-analysis

python $tool collect --progress $progress --left-device $left --right-device $right --scenario dual --warmup 30 --duration 300 --interval 1 --max-mib 2048 --output D:\IPC-Perf\dual-01
python $tool analyze --capture D:\IPC-Perf\dual-01 --output D:\IPC-Perf\dual-01-analysis
```

采样不能快于软件自身约 1 秒的文件发布获得更高原始时间分辨率。快照内 512 条窗口用于补齐两次采样之间的逐帧记录，重复部分按序号去重。额度达到 `--max-mib`、Ctrl+C、读失败均保留已有证据并标出不完整；不会删旧日志腾空间。额度上限最多超出一条采样记录。外部日志写出/分析失败返回非零，保留原目录，使用新目录重跑。不要将这些命令指向应用运行数据目录作为输出。

测量期间记录人工放置台账（Git 外）：每次放置的本地编号、左右位、放上/取下 UTC、预期完整码值、是否有反光/斜放/真实运动、是否读对、是否得到正确格口。相同码的两次实体放置仍要分两行。另记录“有效可读标签在视野中的最短停留时间”和双位实际放置间隔。与原业务记录人工核对，不按条码文本相同推定同实体。没有这些独立真值，脚本只报告帧级与请求级事实，**不能计算包裹正确识别率、误选率或串格口率**。

模拟 RCS 与客户 RCS 的轮次分别记录，不能混在一组性能数字里。脚本不发测试请求、不启动模拟器、不重放 Unknown。不要为测量临时开启详细日志、调试读码或人工补录；这些都会改变工作负载，若确实发生须单列。本包没有取得客户接口调用或现场过机授权。

## 从现有日志分析扫码等待

运维工具的日志中心选择“导出该时段全部日志…”，保存 JSONL。也可使用已复制到独立目录的 `diagnostics/runtime.jsonl` 和轮转文件 `runtime.jsonl.1` 至 `.3`。详细诊断 ZIP 的 `event-index.json` 只保留白名单索引，缺少原文及阶段耗时。原始日志可能含条码和业务报文，输入和输出都在 D 盘私下保管。

```powershell
python $tool analyze-logs --logs D:\IPC-Perf\software-logs.jsonl --output D:\IPC-Perf\scan-log-analysis
```

`--logs` 可接收多个文件，重叠记录按运行实例和日志序号去重。旧的 `collect` 和 `analyze` 仍用于运行快照及逐帧统计。

- `summary.json` 按左、右投递位列出各阶段峰值、最慢阶段、最大队列深度、RCS 最慢结果和证据缺项。每个峰值都带运行实例及日志序号；总览跨所选运行实例，比较时间趋势时按实例分开。
- `timeline.jsonl` 按运行实例和日志序号排列。观察 `Window` 的 `MaximumStageMs` 和 `MaximumDepth`，以及 `Waiting` 和窗口里的本位 `Worker`。同一实例内用 `RuntimeElapsedMs` 作时间轴；`Waiting` 是在途采样，含生产端阶段和已等时长、等待队列深度、最老等待输入和处理中输入的时间戳。等待采样由慢等待触发，两个点之间缺少采样无法判断该区间的队列状态。
- `CameraAcquire` 含等待下一帧，`Decode` 是识码测量，海康原生路线的识码包含在取帧调用内。`DecodeQueue`、`OriginalCapacity`、`LaneWait`、`CapacityWait` 分别表示解码队列、原图容量、投递位生产端串行和业务输入容量等待。`IngressPersistence` 是输入持久化，`BusinessQueue` 是进入队列到取出，`BusinessGate` 是取出后等待业务锁，`BusinessHandler` 是短输入决策及持久交接，不包含异步 RCS 等待。阶段最大值可以来自不同输入；`Slowest` 按 Application 总耗时选取。勿把阶段相加或把窗口最大值当成逐帧分位数。
- `RcsStart` 和 `RcsResult` 单列。结果耗时为应用记载的取格口处理耗时，可含本地处理，可能包括手工、调试和核对请求。只有同运行实例、同侧、同作业及同请求的唯一已收集开始记录才能给结果附上开始序号。缺少结果只表示没有收集到结果日志。
- `StagesNotObserved`、空值、序号缺口及日志丢失计数反映所选证据覆盖。筛选、轮转、保留窗口、日志丢失和缺少在途完成记录都可使覆盖不全。短窗口、仅观察或中断时缺少某阶段也可能是该输入未走该阶段。空值不填为零，实测零保留。没有现场日志时，这些输出只验证分析工具，无法归因现场卡顿。

## 输出和统计口径

| 文件 | 内容 |
|---|---|
| `capture.json` | 场景、设备映射、起止、Python/平台、脚本哈希、采样计划、原始流哈希、是否完整 |
| `samples.jsonl` | 只读快照及采集时间、读取开销、预热/测量标记；读取错误单列，不复用旧快照冒充更新 |
| `summary.json` | 左右增量计数、资源峰值、同采样间隔两侧均取帧的区间数、异常、精确分位数；固定保留未验收结论 |
| `quantiles.csv` | 左、右、`combined` 样本池，以及整个 `process` 的各指标计数、最小、均值、最大、P50/P95/P99 |
| `correlations.csv` | 每次已收集的 RCS 提交结果对应的设备/epoch/帧/观察/作业/原请求和呈现关联；缺失不补旧结果 |
| `stages.json` | SDK/主机/解码内部阶段的计数增量、均值，以及最后 512 样本的窗口分位数 |
| `analysis.sqlite` | 脱离业务数据库的离线统计中间库，保证长采样无需把所有帧保存在内存 |

Pq 用精确 nearest-rank：排序后第 `ceil(q × N)` 个样本；无样本不输出该行，不填 0。`combined` 是左右实际样本合池，**不是两个 P95 的平均值**；三组实验分别比较同一指标、样本数和异常覆盖。CPU 是应用进程累计 CPU 对单调时间的增量，`CpuOneCorePercent` 可大于 100%，`CpuCapacityPercent` 再除应用可用逻辑处理器数（Environment.ProcessorCount，可能受进程配额/亲和性限制；不是全机负载）；不能拆成两台相机的 CPU。采集器自身是另一个进程，其负荷不包含在应用 CPU 中。建议同等条件加做采集前后对照，并检查读取开销、日志体积和磁盘负载。

| 阶段 | 量与边界 |
|---|---|
| 取帧 | `Frames` 为通过校验的 SDK 帧数；`AcquireCalls` 不是有效帧；`NoData` 不是识码失败；`SdkFrameNumberGaps` 是 SDK 帧号缺口，不能等同未解码帧替换 |
| 采集成本 | `sdk.acquire.frame`、`sdk.acquire.no-data`、`sdk.release`、`host.delivery-interval`、`host.capture-work` 等现有阶段；计数/总时长可作测量区间差，窗口 P95/P99 仅代表最后 512 次，不能冒充全程分位数 |
| 待解码 | `DecodeQueueMs` 从主机取得帧的时间到进入解码处理，包含该帧复制/SDK 归还及调度时间，不是无限 FIFO 长度；原图容量等待另看 `image.original-capacity-wait` 和状态采样 |
| 帧替换 | `SupersededDecodeFrames` 包括最新待解码帧替换、停止/边界丢弃、容量等待后选择更新帧，不能单独归因为 CPU；只表示尚未形成识别责任的帧被退还 |
| 解码 | `DecodeMs` 分位数只统计成功完成解码的逐帧样本（含成功解码但无码的帧）；跳过、暂停和拒收不伪装成 0 ms；失败成本可看所有尝试的内部 `decode` 阶段窗口与均值 |
| 有效识别 | `DecodeCompleted - EmptyFrames` 为有候选帧数，`Candidates` 是候选总数；还需经过筛选、完整性及准入。`Delivered` 是交接，不等于新放置或 RCS 接受 |
| Application | `HandoffMs` 是驱动到持久交接耗时；`IngressQueueMs`、`IngressProcessedMs` 是消费等待和输入决策及持久交接（不包含异步RCS等待）的分布；worker 队列深度单列 |
| 放置/请求 | `InputAdmitted`、`SamePlacement`、`InputRejected/Blocked/Duplicate` 分开；只有新放置才发起一次请求。`RcsSubmitStarted/Completed` 与 `RcsQueryStarted/Completed` 分开，查询不计作新提交 |
| RCS/格口 | `RcsSubmitCompletedMs` 包含调用边界及结果提交，不是纯网络 RTT；`DecodeToRcsResultMs` 用同一原始观察的单调时钟。`SlotComposedMs` 是解码至现有 DWM 呈现报告；结果至格口差值只在同一观察与工位匹配时可计算 |

逐帧标识使用 RuntimeId + DeviceId + Epoch + TraceSequence；帧号本身不能跨左右或重连去重。作业 `ObservationId` 是规范化身份，本包在既有呈现队列中按设备/epoch/SourceEventId 映射回原始观察；窗口已退役时保留 null，不猜匹配。取帧与结果/呈现是异步边界，采样窗口两端存在未完成工作：计数比例是**完成区间**统计，可能有前轮在途进入或本轮在途尚未结束，不是完整放置队列守恒式。`correlations.csv` 标出已启动但未采到结果的情况；无码、空托盘、多码、重复放置均不应强行一帧对应一次请求。

计数更新或在途工作恰好跨过测量端点，可能使区间相减得到负的有候选帧数，或替换数超过本区间取帧数。此时保留原始增量，报告 `COUNTER_BOUNDARY_MISMATCH`，对应派生数/比例为 null；不截成 0，也不把超过 100% 的数字当真实包裹漏识率。

呈现指标是已有的同进程解码完成至 DWM 合成栅栏，不代表相机曝光到屏幕光子，也不能证明现场格口物理正确。非当前观察可能已被更新画面替换，没有 `SlotComposed` 并不自动等于 RCS 丢回包。

管理窗口打开时暂停正常自动供包，只在明确操作时执行调试读取和发送。即使两条请求来自同一相机帧，调试请求也只能进入 `DebugRcs*` 计数/事件，不能计入正常提交分位数或借用正常作业的 `SlotComposed`。采到此类事件会报告 `DEBUG_RCS_FLOW_EVENT`，应按实验记录另轮测量；采集器不会干预正在执行的调试请求。

同一观察有完整关联时，另输出 `HostFrameToRcsResultMs` 和 `HostFrameToSlotComposedMs`：用驱动单调时钟的 `HostDeliveryToDecodeMs` 加同一观察的解码后耗时。边界从 SDK 已将帧交给主机起算，不含曝光和未标定的相机传输年龄；不把 SDK 原始时间戳当主机时间，不把 `ObservedToReceiverMs` 与解码后耗时相加造成重叠计时。

阶段 P95/P99 不能相加冒充端到端分位数；只对同一观察身份完整关联的样本计算端到端值，缺证据明确未核对。

## 异常和判定

| 异常分类 | 调查方法 |
|---|---|
| `COLLECTOR_READ_ERROR`、`STALE_PROGRESS`、`LEGACY_TELEMETRY`、`*_UNAVAILABLE`、`INSUFFICIENT_DISTINCT_SNAPSHOTS` | 核对权限/实例/版本/是否退出；先补数据，不得宣布性能通过 |
| `*_WINDOW_LOST_*` | 窗口已覆盖未采到的样本，数值表示缺条数；这些分位数只代表保留样本，不能叫全程分位数。缩短采样间隔、降低外部负载后另轮重采 |
| `RUNTIME_CHANGED`、`CAMERA_EPOCH_CHANGED` | 分段相减，绝不跨重启延用累计数；核对重连、退出和原责任。原请求不重发 |
| `COUNTER_RESET_WITHIN_EPOCH`、`TRACE_COUNTER_RESET`、`FLOW_COUNTER_RESET`、`NON_MONOTONIC_RUNTIME`、`UTC_CLOCK_CHANGE`、`INVALID_NUMERIC_METRIC` | 调查版本、时钟和采样顺序。UTC 跳变不用于改写单调解码耗时；旧版依赖 UTC 的速率明确降级 |
| `DECODE_REJECTED_FRAME`、`CAMERA_FAULT`、`DECODE_PAUSED`、`ORIGINAL_CAPACITY_WAIT`、worker/runtime failure | 对照坏帧、资源所有权、调试或业务守卫；不能把所有等待归因算法 |
| `RCS_UNKNOWN/REJECTED/CONFLICT`、`RCS_DEADLINE_EXPIRED`、`RCS_STARTED_WITHOUT_COLLECTED_RESULT` | 分开调用超时/业务拒绝/身份冲突/测量截止仍在途；Unknown 核对原请求，不自动重试 |
| `FLOW_DEVICE_POSITION_MISMATCH`、`SLOT_POSITION_MISMATCH`、`RCS_FRAME_NOT_CORRELATED`、`SLOT_BEFORE_RESULT_OR_CLOCK_MISMATCH` | 视为关联证据异常，核对左右映射与来源；不展示一条“成功全链路”掩盖缺失 |
| `NON_CAMERA_FLOW_EVENT`、`UNMAPPED_CONNECTION`、无某侧采集进展 | 核对人工输入、实验场景和设备映射；双相机并发条件不足时，不宣称双机性能已测 |

异常计数有的是受影响快照次数（例如 Faulted/等待），有的是缺失事件数或实际结果数；不要将所有异常计数相加当作失败包裹数。`BothCamerasCapturedWithinInterval` 仅证明同一采样间隔两侧均有取帧进展，不证明两个解码 CPU 区间严格重叠。

先检查证据覆盖，再比较三组的 Decode/Queue/Handoff/RCS/Slot 分位数、替换计数和资源曲线。用 `samples.jsonl` 按时间查看替换突增是否伴随解码耗时上升、CPU 增长、原图容量等待或 RCS/持久队列增长。若 RCS 变慢而解码不变，优先调查请求/交接；若 SDK 帧号缺口增长，单列采集/网络；若两侧解码同时变慢并伴随 CPU 增长，才形成 CPU 竞争的待验证假设。

是否满足节拍，必须结合现场给定的有效标签停留窗口、并发包裹间隔、空托盘释放流程、允许的响应时间及独立真值。没有明确要求时输出 `NOT_EVALUATED_NO_SITE_SLA`，不给出“合格/不合格”阈值。高帧替换比例既不能证明漏包，也不能证明不会漏包。真实运动模糊、实物成功率、客户 RCS 和物理完成仍需现场验证。

## 开发复现与验证记录

### 当前 SM 的接件节奏

相机持续采图，放稳时间控制识码交付；1000ms为快速识读目标，超时仅在同件连续可靠在位时降频续读。正式候选变化、NoCode、Scene和会话改变不能独立证明换件；可信移出结束当前轮次，未知时按人工及3000ms成功降级路径处理。自动抑制与原请求执行责任独立保留。

左右相机分别拥有采集、解码、交接队列、原图与放置身份。同码出现在两侧仍是两个独立放置。外部请求等待释放业务锁；一位 RCS 请求未确认、交接慢或本件过期不能成为另一可用位的暂停条件。公共业务事务仍使用一致性锁，共用磁盘或全站 RCS 故障不属于可凭软件假定消失的单相机延迟，须用各位阶段耗时及队列日志区别。

启动核验后自动跳过上次未完成的相机输入收据，保留原记录，不回放，不改写已发请求。正常运行中排队过期的一件显示“已跳过”，同次放置的连续观察不新发请求，取下重上或可信移出并新轮接纳后再处理。已有 Unknown 仍按原请求守卫处理，不能把跳过扫码当作包裹已运走或 RCS 未收到。日志分别记录跳过、取格口发送及结果，不能用“扫码成功”代替“作业完成”。

`--interrupted-scan-skip` 覆盖自动恢复、5.5 秒交接停顿、左右同码、单边 RCS 等待、原图归属和取下重上；`--read-cadence` 覆盖重复观察与 5～8 秒队列停顿的分阶段证据。这些是合成故障复现，不是已经测得现场延迟的唯一根因或节拍上限。

```powershell
. ./scripts/project-environment.ps1
dotnet build tests/Ipc.Application.Verification/Ipc.Application.Verification.csproj -c Release
dotnet tests/Ipc.Application.Verification/bin/Release/net10.0/Ipc.Application.Verification.dll D:/w/ipc-dual-camera-perf-32 --dual-camera-performance
python -m unittest discover -s scripts -p test_dual_camera_performance.py -v
```

Windows 本机验证记录见 [verification.json](https://github.com/yuan2go/importer-pc/blob/a9eb0e808a80071bc7e097c46dac31fd5e23343e/docs/archive/validation/dual-camera-performance-20261103/verification.json)。C# 冻结源码 `9ab212bc`（含 main `90d6fdc9`）：Application 验证项目、MVS 探针、SM WPF 桌面三项 Release 构建均零警告/错误；MSTest 实际执行10组、0失败/0跳过，包含299项子夹具断言。另5组读码/背压/RCS/探针回归317项，共616项 C# 断言。统计脚本冻结源 `7a93ccc7`，15项性能脚本、5项交付说明、3项依赖闭包测试，共23项 Python 测试通过。文档门禁和既有13文件增量格式检查通过；这些数字不代表现场性能。C# 在后续统计脚本/文档提交中未改变，原始日志/TRX只留私有D盘，记录实际文件哈希。

原RCS“未来版本”夹具硬编码12撞到当前版本，已改为当前版本+1，保留只读拒绝及原件不变断言；MVS暂停预览夹具曾在SDK归还前断言，现等待真实归还边界，原断言不变。开发回归还发现并修正了规范化作业身份与原始观察ID的关联差异。最终源码重新完整验证，不用早期结果代记。新 main 恢复的原有 CI 增加本包两组实际链路 selector 及 Python 回归；最终 PR 的远端结果需单独读取，不能用本机通过冒充。

原生采集探针只运行 `--mvs-self-test`/`--mvs-pipeline` 合成端口，不能运行 `--mvs-connect`/`--mvs-throughput` 代替授权。真实设备、目标工控机双相机连续过机、真实运动模糊、客户 RCS、现场长期成功率及验收：**NOT_RUN**。本轮没有修改生产部署或真实设备，也没有生成应用安装包。

## 当前轮次口径

输入完成指本位短决策与受管理异步交接完成，不代表RCS完成。按RoundId另记轮次起止、结束原因和原请求实际尝试耗时，当前轮次、真实在途和历史Unknown分开统计。场景必须以可信移出结束A后再接纳B，换码或NoCode/Scene不单独充当物理边界；详见[轮次生命周期](sm-parcel-rounds.md)。
