# RTX 50 系列自动调优

`auto_tune` 从本卡当前的 V/F 曲线出发，寻找工作区间，再按负载下的实测频率和吞吐量选择 XBAR、SYS 偏移。它支持实验室验证和指定游戏的前台验证。调优可能触发程序退出、驱动复位或系统卡死。开始前请保存工作，退出游戏并结束其他独占显卡的负载。

## 本地安装包

使用同一个 Win64 包里的 MCP、Lab 和 Broker。旧版服务可用于只读预览。实际试验需要调优协议 5，以保证使用批准的光追计划、按设置匹配的故障记录和四轮游戏对照。以下命令在解压目录执行。

```powershell
.\install-local.ps1 -Plan
```

`-Plan` 只检查并显示安装计划。决定安装后运行 `.\install-local.ps1`，按提示确认。安装器会先备份，再重启服务。已有临时试验将结束，已批准的 Daily 会重新应用。之后重启使用 MCP 的客户端。恢复旧版用 `.\install-local.ps1 -Rollback "安装器显示的备份路径"`。从源码目录可用 `.\build\install-local.ps1 -Source .\out\bundle -Plan` 检查。

## 使用

在 MCP 客户端调用 `auto_tune`。先用以下参数只读检查显卡、实测曲线、可调域、工作点和历史崩溃记录。预览不启动会话、不加载压力测试，也不写显卡。

```json
{"previewOnly":true}
```

如果 `matching_broker` 为 false，先检查服务版本及读数。若 `effective_mismatch` 有内容，先检查驱动回读、其他超频工具和频率锁。

**自动搜索并在游戏里验证**。把示例进程名换成游戏本体。首次调用会请求一次试验授权，不需要额外调用 `begin_session`。按 MCP 返回的确认方式批准后，同一任务会完成后续测量。

```json
{"gameProcess":"dota2.exe","gameMinutes":20,"maxCrashes":3,"stepMhz":7.5}
```

**只验证和修复现有曲线**。把两个搜索上限都设为零，保留 XBAR、SYS 的当前设置，跳过向上搜索。

```json
{"gameProcess":"dota2.exe","maxGainMhz":0,"domainGainMhz":0,"stepMhz":15}
```

**默认流程**。传入 `{}`，省略 `gameProcess`。实验室确认通过后，如果检测到已安装的 Quake II RTX，程序会自动启动离线演示，累计 120 秒有效前台渲染再退出。演示包含光追重载、轻重切换、突发负载和分辨率变化，使用独立游戏配置，不改变功耗、风扇或频率锁。未安装时直接跳过。仅做实验室验证请传 `{"quakeRtx":false}`。

预览中的 `quake_rtx.state` 显示 `planned`、`not_installed`、`needs_setup` 或 `disabled`。请先在 Steam 完成免费演示内容的首次设置并正常退出。自动启动只支持已核对的 1.8.0 构建。其他版本可关闭自动启动，另用 `game_test`。部分型号首次运行需在本机确认。运行中的游戏不会被接管。

`lab_status.quake_rtx` 单独记录各次演示的进度和结果。只有核实恢复且匹配当前试验的崩溃才进入回退流程。混合候选先撤销时钟域增益，核心候选按最小有效步长回退，重新做实验室和光追验证。热停、取消、丢失证据或恢复未确认均不推荐。演示通过只计作 `result.quake_validated`，不会代替指定游戏的 `game_validated` 或 `performance_validated`。

1. 先关闭游戏，通过 `lab_status` 查看进度。指定游戏并搜索增益时，按提示依次在起始配置 A1、候选 B1、恢复的起始配置 A2、复测候选 B2 下运行同一场景。每轮只在提示时退出。B2 通过对照后继续游玩。比较不通过可以提前结束。已知有问题的起始配置跳过对照，只做修复验证。指定游戏的对照仍需手动操作，自动光追演示单独运行。详见[游戏性能判定](game-tuning.zh-CN.md)。
2. 游戏闪退时，程序核对后台记录或 Windows 应用程序错误中的进程名、PID 与时间。若确实崩溃却没有系统事件，可在该次试验仍有效时立即调用 `mark_crash`。已自动记录的故障无需再次标记。正常退出、读数丢失和试验被替换均不会被判为稳定。
3. 确认故障后，按提示关闭仍在运行的游戏。等待核心复测完成，再按提示重新进入游戏。每次尝试都重新累计负载时间。首次等待游戏最多 30 分钟，每次尝试总时限为 30 分钟加上目标游戏时长的三倍。
4. 运行中可用 `lab_stop` 取消。取消或失败后查看 `recovery_error`。有恢复错误时先核对 `card_report` 并处理恢复，暂缓新试验。已完成的任务用 `back_to_daily` 恢复。
5. `done` 只表示流程结束。当 `result` 为空时，查看 `why` 和 `recovery_error`，不要保存。只有 `result.performance_validated=true` 才能报告测到游戏收益。成功会留下临时试验。先检查 `trial_still_active` 和 `result.working_curve`，再用 `preview_daily` 查看将保留的内容。只有用户单独批准 `keep_as_daily` 后才会持久保存。

## 参数和判据

| 参数 | 默认值 | 作用 |
|---|---:|---|
| `maxGainMhz` | 150 | 核心工作段向上搜索的最大增量，0–1000 MHz |
| `domainGainMhz` | 120 | 每个可用域相对起始偏移的最大增量，0–1000 MHz |
| `stepMhz` | 7.5 | 最小回退单位，可指定 15 MHz |
| `maxCrashes` | 3 | 整个会话允许记录的失败次数，1–20。用完即停止，不再写下一次试验 |
| `maxTempC` | 85 | 允许指定 40–100 °C。驱动温度余量降到 2 °C 或更低也停止 |
| `gameMinutes` | 20 | 每次游戏验证需要累计的有效前台负载分钟，1–240 |
| `gameProcess` | 省略 | 进程名，可带 .exe，不能包含路径 |
| `quakeRtx` | true | 检测到已安装的 Quake II RTX 时自动运行前台演示 |
| `compareGame` | 自动 | 指定游戏且至少一项增益上限大于零时开启。设为 false 只检查游戏稳定性 |

自动调优在每次写入和每次启动负载之前，最多等待 90 秒。开始时核心温度需比上限低至少 12 °C，驱动报告的温度余量若可读则需至少 10 °C，利用率不超过 50%。`cooldown_seconds` 记录累计等待秒数。实测温度距上限只剩 2 °C 或驱动温度余量不超过 4 °C 时，停止继续升频，过热候选不获推荐。这些是本工具的筛查阈值。

- **曲线搜索**采用本卡的拐点、工作电压范围和实际覆盖点。每轮用 Burn 12 秒、Solo 20 秒、Sweep 24 秒筛查。相同电压和频率连续出现至少 0.75 秒才计入筛查。全段升频没有收益时，如果重载和轻载持续时间最长的可编辑点可区分，再分别尝试局部提升。只有频率有实测收益且吞吐与其他负载表现满足判据的方案才会进入下一步。最终用 `vf` 复测 150 秒，每个计入的电压与频率组合必须连续保持至少 2 秒。通过后，再由独立进程执行 45 秒全网格 C01，使用 CPU 核对每一批结果。详见 [V/F 验证](vf-validation.zh-CN.md)。
- **历史定位**读取本卡的试验记录、V/F 驻留历史和最近的驱动复位轨迹。优先使用故障电压。缺少故障电压时，试验末尾 30 秒内需有至少 10 秒有效记录，且同一实测电压的时间占比至少 60%。自动试验核对显卡、驱动和起始配置。旧 Daily、无对应曲线的轨迹和单独的域试验不能直接触发核心降频。重复故障只形成同一上限。
- **保形回退**从工作段起点到曲线末端整体下移，保留下方启动斜坡和顶部平台。若 7.5 MHz 无法让整段等量下降，则试 15 MHz。触及固件限制或回读不一致会停止。比较历史故障时，按同一组当前基础频率重算历史曲线和候选曲线，计入左侧点托起的平台。只有实际落点低于历史故障档才能解除限制，已降到该档以下不会重复扣减。每轮游戏复测都要重新覆盖本次修复涉及的各个游戏故障点。每个点至少累计目标时长的 10%，最多要求 10 秒。`revisited_by_point` 显示各点已累计的秒数。落在可编辑点之间的故障以原始电压单独记录在 `revisited_by_rail_uv`，相邻电压不能代替。复测要求同一电压和频率连续命中，可编辑点还要符合当时的驱动回读。
- **域联调**使用 30 MHz 的搜索步长，比较 XBAR、SYS 和两者联动。每次按 A、B、B、A 顺序跑四次，检查实际域频率、L2 与显存带宽、核心频率和重复性。无实测变化的偏移不会入选。开始时无控制或读数的域会出现在 `skipped_domains` 中。自动流程不改变功耗、风扇、显存、频率锁或电压需求。
- **结果解释**中，`game_clocks` 使用最近 30 秒内的有效前台样本。`result.working_curve` 按电压展示每点增益。`runs[].coverage` 分别列出持续命中的电压、与负载下驱动频率一致的点、未证实点及中间电压。`runs[].pairs` 给出各阶段持续观测的组合。`oracle_verdict` 记录独立校验结果。驱动把半档读作整数 MHz 时，7.5 MHz 可显示为 7 或 8 MHz。`full_status` 指向完整本地记录，MCP 输出只保留各类最近八项。通过仅代表本次负载和覆盖范围，其他游戏或更长时间仍需验证。

如果最终 Sweep 的首尾两次从全负载切换到轻负载都出现至少 90 MHz 的重复跳频，自动增加一段 30 秒 Leap，结果见 `runs[].jump`。没有复现跳幅会停止推荐。单次峰值不会触发这段测试。游戏阶段发生故障时，后台用最后一次前台负载的时间核对对应读数。混合试验失败会撤销 XBAR 和 SYS 增量。只动过域的失败保留起始核心曲线。下一次同配置搜索会避开曾在游戏中失败的域调优。

## 历史记录的边界

自动试验按设备、固件、驱动、工作范围、时钟域、起始曲线及 Daily 的实际写入值匹配。存档名、备注、保存时间和温度引起的基础频率变化不影响匹配。完整扫描可见的试验记录，正常试验不会把旧故障挤出搜索范围。旧预览版的记录只有在能准确重建原指纹时才用于限制。单独的复位轨迹仍要核对时间、驱动及当前 Daily 的复位备注。

## English quick start

Call `auto_tune` with `{"previewOnly":true}` for a read-only plan. Start with games closed. A confirmed candidate gets 120 credited seconds of foreground Quake II RTX if installed. Complete Steam’s free demo setup first. Use `quakeRtx=false` to disable automatic launch. Check `result.quake_validated` separately. Supply `gameProcess` and follow `lab_status` to play the starting settings and candidate twice each (A1/B1/A2/B2). Disable frame generation and dynamic resolution. Each pass measures two consecutive 36-second windows. Use `compareGame=false` for stability only or set both gain limits to zero for repair only. After a confirmed core fault the working curve moves down by one realizable 7.5 or 15 MHz step. The next pass must revisit the failed point. Use `lab_stop` to cancel. An empty `result` means there is no recommendation. Only `result.performance_validated=true` supports a measured gaming gain. A successful trial stays temporary until separate approval through `preview_daily` and `keep_as_daily`. Use `back_to_daily` to revert.
