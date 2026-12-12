> 本文保留形成时的设计及验证背景。当前 SM 实施及验收见[文档索引](../INDEX.md)与[实施手册](../operator/implementation-guide.md)。

# 卡顿与容量批 · 运行与维护

以下容量估算与既往测量保留原适用范围。当前验证入口见本文末尾，历史结果不能作为当前版本的通过记录。

## 快照与详情

历史归档数量首次从独立只读连接读取，拥有取消/停止资源；归档修订变化才刷新，已知本实例归档增量直接更新缓存。业务gate内不执行count(*)。复杂作业原件投影按业务修订/管理授权缓存，实时设备健康、到期判断、进度和阻断每次重建；不能让缓存延长Ready或管理权限。每个Application API调用仍反序列化独立副本；并发窗口只合并同一授权状态下的在途UI读取，草稿、选择、CAS和反馈归各窗。

作业详情按冻结请求/回执身份及明确的可变状态组成修订键。结构化详情可见时后台生成，原JSON仅在诊断区域实际可见且有管理模式时生成；每窗最多一个生成任务，切换选择/授权后旧结果不发布。显示最多65536个UTF-16字符，截断明确提示；“复制完整快照”后台重新读取本地原件并按当前权限返回完整JSON，不向RCS发Query、不裁剪数据库原件。复制期间选择/权限变化不复制旧对象。未测出热点的其他配置文本路径不顺手重构。

## 备份范围变更

历史的在线整库备份和计划备份已退役，相关耗时与取消行为仅适用于当时的版本。当前的 [长稳离线分析](win11-24x7-stability-remediation-01.md) 只核验已有完整证据集。清理、核验和外部核对都不提供恢复缺失原件的能力。

## 容量阈值与估算

已有硬准入reserve保持：free < MinimumFreeBytes时阻断。新增两级提示：默认Critical=2×reserve（保留旧预警边界）、Warning=4×reserve，必须reserve < Critical < Warning。4×/2×代表在硬围栏前保留3份/1份reserve的维护响应余量，是技术相对默认，不是现场磁盘足够的证明；64MiB旧reserve默认也不是现场推荐。预警/状态变化及近期预测进入诊断日志和管理模式现有辅助状态。

完整候选Retention可配置WarningFreeBytes、CriticalFreeBytes；空值采用上述派生默认。通过既有完整配置导入/审阅/保存及受控重启生效，常规参数表单保留未改的高级项。只展示片段示意，不能单独作为完整配置导入：

```json
{"Retention":{"ResidentHistory":200,"MinimumFreeBytes":536870912,"WarningFreeBytes":2147483648,"CriticalFreeBytes":1073741824,"WalWarningBytes":67108864,"WalCheckpointSeconds":60}}
```

近期天数使用每分钟采样、最多12个样本的SQLite物理页增长与准入序列差，时间用单调时钟。B=ΔDBBytes/ΔJobs，r=ΔJobs/ΔSeconds，剩余天数=max(0,free-reserve)/(B×r×86400)。没有正增长/新作业时明确InsufficientSamples，不把空闲或复用页猜成无限天数。只估计近期数据库物理增长；图像、日志、备份、未决积压和未来流量突增须另预算，不自动删除任何责任数据。

现场容量公式：峰值或经确认全天平均λ件/秒，d天，实测完整每件净增长B，则历史预算H=λ×86400×d×B。再加永久身份索引的年限增长、最长未决/图像积压、日志、WAL、完整备份集N份、一次维护超期增长及恢复工作区。需求可用空间至少覆盖全部同时在盘对象；同卷VACUUM沿原规则另需约2倍DB加reserve，完整备份不因线上退役自动销毁。reserve应覆盖近期增长率×运维响应时间以及必要恢复余量；由维护响应周期推导阈值，不能只按盘标称容量选数值。

PR106的604800约9.46GB是完整合成档案，不是现场、真实RCS或真实相机实测；其约15.6KB/件只能作为该合成规格示例。本站应分别测HDD/eMMC/SATA SSD等实际介质下FULL提交P95/P99、持续写入、备份/恢复及断电行为，不能由容量或CI推断磁盘延迟/可靠性。7天、60件/分钟全天上界为604800件；30天2592000件，本包没有运行后者。按剩余天数和完整维护耗时安排提前维护/扩容；运行中不VACUUM、不自动到期清未决。自动清理须在站点策略中启用，清理期限与开关分别配置。

## 自动历史清理

启用后按站点时区的设定小时启动。自动清理前完整备份暂未启用，旧份数参数继续兼容读取。清理不以备份为前提。原请求未决、在位、原始回执未收口、有待处理命令或未核实冲突时保留相应记录。退休保留永久身份、统计和防重事实。

- 单批最多检查 512 行，先按物理行号分页，再判断资格。每轮依次处理驻留作业、归档作业、已处理输入和已结束轮次。每阶段固定行号上界，新增行留到下轮。单批归档和退休合计最多 64 次、清理输入最多 256 条、压缩轮次最多 128 条。
- 每批进入业务锁后用单调时钟计时，20 毫秒用尽后让出后续工作。正在执行的 SQLite 语句、原件校验、FULL 提交和文件系统调用不能抢占，须在目标盘测量持锁尾延迟。图片在锁外按每批最多 128 个目录项检查，先用独立只读连接确认已退休，再删除对应文件。重启后从目录起点重新核验。
- 任一阶段有余项，250 毫秒后允许下一批，由 100 毫秒维护循环调度。跨午夜继续本轮，全部完成才等待下一日。按每秒一件估算，每天新增 86,400 件。若每件各有一次归档、退休、输入清理、轮次压缩和图片检查，分阶段按满批估算约需 4,388 批。还要计入受保护行和未到期历史的扫描、时间预算导致的短批、设备争用及文件重试。以实际批次耗时与完成量核算净消化能力。
- DB14 已有的 `parcel_retention_runs` 表中，`automatic-retention-v1` 行保存最近可信 UTC、断点、暂停和上次完成时间。`backup_hash` 为空。重启从已提交断点继续，断点落后时按数据库事实安全复查。首次启用建立时间基线，此后至少每五分钟在维护检查时刷新。重启后早于可信时间或晚于它超过 48 小时，或运行期间时钟回退、UTC 与单调时长相差超过五分钟时，状态显示“等待系统时钟稳定”。暂停期间不会把异常时间写成新基线。请检查日期和时间同步。正常停机超过 48 小时也会暂停。请在独立运维中验证管理密码，进入维护页，对照可信时间核实本站日期、时间、时区及最近作业时间，选择“确认时间并恢复自动清理”。确认框默认取消。确认时要求本站时间不早于原可信时间和留存业务事实，至少观察 5 秒且 UTC 与单调时长相差不超过 1 秒。超过一分钟、切换实例、授权失效或核对期间业务修订变化时请刷新重核。确认、管理操作记录和命令回执同事务提交，保留清理断点。下一次维护检查按原计划运行，可能立即清理已过期的详情和图片。未决请求仍受保护。不要手改业务库。时区和夏令时只影响排班。清理时钟不裁决投递、取件或外呼结果。

使用 `--retention-cleanup` 验证分页、重启、归档计数和图片保留。设置 `IPC_RETENTION_MILLION=1` 可将合成受保护输入前缀扩大至一百万行。

## WAL与导出

每实例单个后台任务默认每60秒执行独立连接PASSIVE检查点，记录文件前后大小、生命周期高水位、busy、log/checkpointed/backlog帧及逻辑回收。默认超过64MiB告警（技术观测阈值，须按实际写入和最长读窗口调优）；Retention.WalWarningBytes为1MiB～1TiB、WalCheckpointSeconds为1～3600秒。日志及辅助状态均可见，观察失败明确Unavailable。停止等待这个真实任务，不遗留连接。

PASSIVE不强制等待所有读者；busy=0不等于全部完成，须比较log与checkpointed帧。读者结束后完成检查点表示WAL可复用，不承诺物理文件立即变小；绝不手删活动WAL。同一业务实例最多一个历史导出，第二个明确拒绝，原10万行/64MiB/2分钟预算和完整筛选/回执保留，未重构导出。

技术依据：[SQLite PASSIVE及三列结果](https://www.sqlite.org/pragma.html#pragma_wal_checkpoint)、[分步在线备份](https://www.sqlite.org/backup.html)、[dotnet-counters采集](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters)。本地实测、夹具和目标现场资格分别记录，不以资料声明替代实测。

同一窗口的新刷新不加入自己的旧请求；消费者用弱身份登记，不持有已关闭窗口。详情缓存还包括显式选择generation，普通500ms快照替换不增加该generation。

## 当前隔离复现入口

历史 UI 参数 `--latency-capacity` 及其 `--latency-*` 子参数已退役。现行 UI 验证只接受一个选择器，无工作区位置参数。以下命令分别运行双相机性能、合成稳定性和原生排版检查。它们不复现历史 60 万行详情序列化测量，也不提供现场延迟上限。

```powershell
. ./scripts/project-environment.ps1
$env:IPC_VERIFICATION_WITHOUT_VENDOR_RUNTIME = '1'
dotnet build tests/Ipc.Application.Verification -c Release -p:BusinessModule=Sportmaster -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw '应用验证构建失败' }
$verification = 'tests/Ipc.Application.Verification/bin/Release/net10.0/Ipc.Application.Verification.dll'
dotnet $verification $PWD.Path --dual-camera-performance
if ($LASTEXITCODE) { throw '双相机短测失败' }
dotnet $verification $PWD.Path --win11-stability
if ($LASTEXITCODE) { throw '长稳短测失败' }
dotnet build tests/Ipc.Desktop.UiVerification -c Release -p:BusinessModule=Sportmaster -p:RestoreLockedMode=true
if ($LASTEXITCODE) { throw '界面验证构建失败' }
dotnet tests/Ipc.Desktop.UiVerification/bin/Release/net10.0-windows/Ipc.Desktop.UiVerification.dll --typography
if ($LASTEXITCODE) { throw '排版验证失败' }
```

排版检查需要可交互的 Windows 桌面。双相机分阶段测量见[双相机性能测量](../design/sm-dual-camera-performance.md)。回归门禁的检查项和结果计数见 [CI 策略](industrial-ci-policy-01.md)。
