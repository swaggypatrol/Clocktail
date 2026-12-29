# 如何判断 Clocktail 实际测到了哪些 V/F 点

Clocktail 将计算正确性、持续工作点和游戏稳定性分开报告。一轮合成负载通过，只能为那次实际执行的工作提供证据。没有到达的电压、没有匹配的频率和未运行的游戏仍待验证。

## 选测试

| 目的 | MCP 调用参数 | 如何判断 |
|---|---|---|
| 看高低负载之间覆盖了哪些点 | `lab_test`，`{"profile":"vf","maxTempC":85}` | 先看 `workload_passed`，再看 `passed` 和 `vf_coverage` |
| 检查大幅重载转轻载 | `lab_test`，`{"profile":"core","maxTempC":85}` | 看 Leap 的 `valid_cycles`、`leapt`、`repeated_mhz` 和 `held` |
| 验证某个电压在热态的工作频率 | `lab_test`，`{"profile":"vf","targetPoint":91,"targetClock":"loaded","maxTempC":85}` | 点号来自本卡 `curve_around`。看 `target_vf_qualified` 和每阶段 `target_loaded_longest_seconds` |
| 检查 FP32 计算是否符合独立参考结果 | `lab_test`，`{"profile":"aria","seconds":180,"maxTempC":85}` | 确认 `oracle_verified` 及完整批次。指定点时还要看实际驻留 |
| 按游戏验证或修复曲线 | `auto_tune`，先用 `{"previewOnly":true}` | 见[自动调优说明](auto-tune.md)。试验另需授权，游戏通过后再评估是否保存 |

示例中的点号仅作说明。`targetPoint` 只观察，不锁压、不写曲线。`targetClock` 默认 `starting`，要求所选电压、开始时的有效频率、实测频率和同期驱动回读一致。`loaded` 允许驱动曲线随温度变化，同一段内仍须保持相同的实测电压和频率。两者均要求至少 2 秒连续命中。若要比较同一固定频率，选 `starting`。

## 各段在测什么

`vf` 默认 150 秒。每个阶段的启动、数据准备和校验还会增加墙钟时间。

| 阶段 | 时长 | 作用和边界 |
|---|---:|---|
| Burn | 30 秒 | 持续 FP32 负载。确认预热和建立参考值后实际比对了结果。功耗受限时频率可能低于曲线读值 |
| Solo | 45 秒 | 轮换参与工作的 SM，尝试离开功耗限制。只记最后一次调节之后确实保持住的区间 |
| Sweep | 60 秒 | 复用 Solo 的混合运算内核，按实测时钟和功耗在重载与轻载之间补测，分别保存八段结果 |
| Pulse | 15 秒 | 检查间歇性负载下的计算错误。采样可能落在空档，不计入持续覆盖 |

Sweep 起止都用 100% → 20% 的 SM 份额，中间四段按已测频率差、功耗差和可分割宽度依次选择间隔。该比例表示参与的 SM 份额。两次降载都需实测功耗至少下降 10%。每段至少 2 秒并完成至少 3 个工作块，至少 95% 的工作块要达到预期占用，内部计时频率至少为所报中位频率的 93%。每次切换后的前 0.5 秒不计入持续覆盖。各阈值是筛查规则，不能推导故障概率。

`core` 保留 Burn 30 秒、Solo 60 秒、Leap 60 秒，适合单独检查大幅跳频。Leap 重载和轻载各约 1.5 秒。至少有 3 个有效周期，至少一半的全部周期中，轻载连续两次读数须比重载后段的中位频率高至少 90 MHz，且占用和有效时钟检查合格。单次峰值不足以通过。小幅跳频的曲线可能得出证据不足，此时仍可单独评估 `vf` 的工作区间。Sweep 和 Pulse 的结果无法替代 Leap 的判据。

FP32 的 Burn、Light 和 Pulse 共用计算内核。固定输入会把结果同参考缓冲区比较，CPU 只独立抽查部分线程。Solo、Leap 和 Sweep 复用另一套 FP32、整数和 INT8 混合负载。各通道使用块间多数判断，能发现局部差异，对所有块同向出错有盲区。C01 使用独立的 CPU 参考值，逐批检查结果位、每八步的中间摘要、缺失及过期输出。`aria` 和 `c01_test` 使用同一 C01 实现。C01 的 CPU 准备和校验会占用时间，只有实测 GPU 执行时间达到测量期的一半才开放驻留统计。该比例仍是整段估计。显存、延迟、L2 与实际游戏分别验证其他路径。

## 如何读结果

- `workload_passed` 要求子进程正常退出、完整执行指定阶段并通过计算校验。热停、监控丢失和执行不完整都不能通过。
- `phase_observations` 中的 `paired_samples`、`most_sampled_vf`、`target_samples` 包含阶段内的暂停。`target_samples` 始终对照起始频率。判断持续命中要看 `loaded_vf` 的 `longest_seconds` 及 `longest_effective_seconds`。
- 每个有效轮询需有温度、功率、电压和频率，读取耗时不超过 125 毫秒。利用率须至少 60%，或至少 25% 且功率至少 150 W。仅累计同一工作窗口中间隔不超过 375 毫秒的相邻读数。换点、丢样、慢读、冷闲置、冲突的同时间戳和阶段切换都会中断连续计时。读数是离散观测，无法排除轮询间发生短暂变化。
- `vf_coverage.sustained_voltage_points` 按精确电压列点。`matched_effective_points` 还要求同期有效频率与实测频率相差小于 1 MHz。`unmatched_effective_points` 是曲线工作范围中缺少这种证据的点，部分点可能在当前配置下不可达。`unmapped_uv` 保留没有唯一可编辑点的原始电压。相邻点不代领覆盖。
- `vf` 需要 Burn、Solo 和 Sweep 各有持续组合，至少两个不同的可编辑电压被持续命中，且 Solo 或 Sweep 在高于某个持续 Burn 电压的位置匹配同期有效频率。额外指定目标时，目标也必须合格。设备不符、曲线变化、共享负载、复位状态不明或覆盖不足会阻止通过。`passed` 为最终结果。
- `evidence_path` 指向每张卡的 `lab/vf-evidence` 目录中的本次 MCP 实验室报告，保留最近 30 份。保存失败会返回 `evidence_error`。自动调优在各自的任务目录保存状态和工作进程报告。报告仅用于诊断，不自动批准 Daily。

自动调优每轮先用 56 秒筛查，暂用 0.75 秒连续门槛。确认时要求完整的 150 秒 `vf` 和独立的 45 秒全网格 C01。若任何阶段没有达到判据，任务不推荐该曲线。覆盖不足、温度中断和一般退出都不会被当成崩溃去降频。真实游戏需要单独在前台运行。故障点修复后要重新累计相同电压的有效负载时间，工作区间内有多个故障点时每个都要通过。

## 遥测局限

[NVIDIA 的利用率和 T.Limit 说明](https://docs.nvidia.com/deploy/nvidia-smi/index.html)解释了利用率的采样周期及相对最高工作温度的余量。利用率会反映前一段时间的活动。温度余量降到 2 °C 或以下会提前中断测试，即使还没达到指定的绝对温度。温度保护触发本身不足以认定已经降频或显卡失稳。

[PTX 的 %smid 说明](https://docs.nvidia.com/cuda/parallel-thread-execution/index.html)指出处理器编号可能不连续。实验室先在校准时识别实际编号，再轮换工作集合。[CUDA 的时钟函数说明](https://docs.nvidia.com/cuda/cuda-programming-guide/05-appendices/cpp-language-support.html)说明计时也可能包含调度等待。内核计时与外部传感器交叉检查可以筛掉明显偏差，无法测量瞬态电压波形。
