# RTX 40 (Ada) field notes: what one 4090 showed

Measured on one card: ASUS ROG Strix RTX 4090 GAMING OC (AD102, subsystem 1043:889C), VBIOS 95.02.18.80.88,
drivers 621.40 and 621.47, Windows 11, fork branch `feature/ada-support` (0.10.0-ada.1), 2026-12-01 and 2026-12-02.
These notes are observations for whoever continues the Ada port. They are not tuning advice. Other boards and drivers
may differ.

## 1. XBAR / uncore (open: not finished)

**State:** `tune_uncore` cannot start on Ada. Hand tests gave the XBAR-offset-only answer for this card.

- **The clock propagation ratio is empty.** `ClockRatio.Read` / `Plan` read `ClkPropTopRels` control +0x68, relation
  mask from the info's +8. On the 4090 the control block's +0x68 reads 0, so `tune_uncore` fails with "the driver
  returned an empty clock propagation control block" and `card_settings.clock_ratio` reports the same error. The info
  call itself succeeds (relations non-zero). Not yet checked:
  - whether Ada keeps the ratio at another offset or relation index;
  - whether the block needs a different buffer size or call form (the 5090 used 0x5798 r1 in a 0x8000 buffer, 0x75c r1
    in a 0x2000 buffer);
  - whether Ada has no propagation ratio at all.
  Next step: dump the whole control block (`ClockRatioReading.NonZero`) on Ada and compare it with the 5090 layout.
- **A GPC clock cap also caps XBAR.** With `set_clock_lock maxMhz 2280`, `perf_limits` shows the xbar ceiling at
  2040 MHz, set by `CLIENT_LOW_STRICT_GPC_MAX` (about 0.895 × the capped core). XBAR follows the core cap even with no
  readable ratio.
- **XBAR offset does work** (`adjust_xbar`, voltage demand 0):

  | XBAR offset | XBAR MHz at nvgwls load 50 | Core | Result |
  |---|---|---|---|
  | 0 | 2040 | 2280 MHz at 880 mV | baseline |
  | +100 | 2130 (SYS also +90) | same | pass. llama.cpp generation +0.6 % (noise), tokens per joule flat, about +2 to 8 W |
  | +300 | 2340 | 2280 MHz at 885 mV | **driver reset (TDR) within 2 s**, recovered without a reboot |

  On the 5090, XBAR +100 gave +2.7 to 3.1 % generation. On this 4090, at the minimum core voltage, it gave nothing
  measurable. Not tried: XBAR at stock voltage (~1.0 V), XBAR with voltage demand, or voltage boost.
- **Scope note for a future `tune_uncore` on Ada:** the search climbs XBAR voltage demand and voltage boost as well as
  the offset. Some users only allow normal Afterburner-style controls. An offset-only mode, and skipping the ratio axis
  when it reads 0, would make it usable on Ada and for those users.

## 2. Memory offset: the lab's P-state differs from games

- CUDA compute (llama.cpp and Clocktail's memory lab) runs in **P2**, memory base 10251 MHz. Graphics and Vulkan (games,
  Memtest Vulkan) run in **P0**, base 10501 MHz. The same offset is therefore **250 MHz higher in games**. This comes from
  the driver's "CUDA - Force P2 State", which is on by default.
- `tune_memory` found the edge in P2: +1875 passes, +1900 fails, which is 12126 / 12151 MHz effective. It recommended
  +1825.
- At +1825, Memtest Vulkan (P0, 12326 MHz) logged hundreds of errors in seconds, then **bugcheck 0x133
  DPC_WATCHDOG_VIOLATION**. +1800 (12301 MHz) failed in 1.4 s. +1500 (12001 MHz) passed 20 minutes clean.
- The 5090 showed the same memory clock in CUDA and graphics work, so this looks like an Ada (and older) issue.
- Finding the edge by failure is the method working as intended. The problem is only the recommendation: its margin
  below the edge was measured in P2, so in P0 it sits about 200 MHz above the edge that was tested.

**Proposed rule (not implemented here).** Keep the recommendation at the same effective clock in both P-states:

- recommended offset = the usual recommendation − (P0 memory base − P2 memory base).
- On this card that is +1825 − 250 = **+1575**, which runs 12076 MHz in P0, 50 MHz under the tested edge as intended.
- Read the gap from the card's P-state base clocks rather than hard-coding 250. Other boards and drivers may differ,
  and with "CUDA - Force P2 State" turned off there is no gap.
- Measured status of that number: +1575 itself was **not** tested in P0. +1500 passed 20 minutes of Memtest Vulkan,
  +1800 failed. The P0 edge could also sit below the P2 edge in effective MHz.

**Suggested workflow for raising it back** (for the manual, if the rule is adopted):

1. Start from the adjusted recommendation.
2. Raise in small steps (+25 to +50 MHz) and run Memtest Vulkan at each step. **Stop on its first error**: on this card,
   left running with errors it ended in a bugcheck.
3. When a step passes, confirm it in real games or a 3DMark stress loop before keeping it.
4. Never go above the edge `tune_memory` found, expressed in effective MHz (+1875 here, 12126 MHz). Nothing above it has
   been tested.

## 3. Flat V/F tops drift onto a higher-voltage point

- Ada's stock V/F points move ±15 MHz between reads, with temperature and state. Example: index 74 read 2475 and 2490;
  index 80 read 2610 and 2625.
- Offsets are fixed, so after `flatten_curve` + `adjust_curve` one high-voltage point can end up 15 MHz above the flat.
  The effective curve is monotonic, so every point from the flat start up reads the same clock. Seen: a "flat 2475 from
  885 mV" ran **2490 MHz at 955 mV** (nvgwls) and **1.01 V** (llama.cpp generation, HWiNFO). That cost about 60 W.
- A guard band (lowering the points above the flat start by 75 MHz) was **not enough**: the driver still sometimes
  picked a high-voltage tie.
- **A max-clock cap at the flat clock** (`set_clock_lock maxMhz`) fixed it. The card held 0.87 to 0.89 V through every
  run. On this card a cap alone on the stock curve gives the same result: cap 2280 runs 2280 MHz at 880 mV.
- Suggestion: `flatten_curve` on Ada could set or recommend the matching cap. `keep_as_daily` already keeps a cap.

## 4. Smaller things

- **VMIN moved from 875 mV to 880 mV between days** (`card_settings` limits_mv.vmin reads 875). `flatten_curve(875)`
  was then refused.
- **Partial pair hazard:** when the flatten was refused, a parallel `adjust_curve +150` still applied to the
  un-flattened curve, giving +150 MHz on every point. A single "flat top at X MHz from Y mV" operation would prevent a
  half-applied pair.
- **A driver reset clears every trial setting on the card** (curve, cap, memory, XBAR), while the session still
  records them. A relative revert sent afterwards (`adjust_xbar −300`) then lands on the cleared value. Re-read the card
  after any reset before reverting.
- **Rail offsets:** `card_settings` says REL/ALT/OV/VMIN writes are not offered (driver 621.01+ accepts them and changes
  nothing). On this card they were never needed.
- **Unexplained GPU-lost events (3) during early testing**: black screen, fans 100 %, no nvlddmkm event, no bugcheck.
  Two were on the stock curve with a power cap (315 W / 360 W) during llama.cpp 64k–96k prefill. A 45-minute
  reproduction of those conditions did not repeat them. One was a 0.875 V undervolt with only 30 MHz margin, in
  Speed Way. Treat the cause as open.

## 5. Useful automated loads on Ada

- `stress_test` (nvgwls) load 50 is the sharpest low-voltage gate: failures show as exit-6 data errors before any hang.
  Load 100 is a power virus that pulls the clock down to VMIN under a power cap.
- llama.cpp long-context prefill (14B, q8_0 KV, 64k–96k) is a realistic heavy compute load. It needs the CUDA runtime
  on PATH, or it silently runs on the CPU.
- Memtest Vulkan v0.5.0 is the P0 memory check the CUDA lab lacks. Stop it on the first error, because left running
  with errors it ended in a bugcheck.

## 6. Reporting gaps seen on Ada (cosmetic, not fixed here)

- The "Tested on" text still says RTX 50 series on an Ada card.
- MSVDD is reported as "unreadable". Ada has no MSVDD rail, so "not present" would be accurate.
- The NVVDD output current limit is not identified. On this card it is record 13, 648 A, class 0xd.
- Thermal channel reads fail on Ada; capabilities could report them as unavailable instead of erroring.
- `tune_uncore` and `card_settings.clock_ratio` fail with the raw empty-control-block error (section 1) rather than a
  plain "not available on this card".
- Aria / C01 (sm_120 cubin) correctly reports itself unavailable on Ada. The other lab workloads (core burn/solo/leap,
  memory, latency, L2) JIT-compile and run.

## 7. Validation summary on this card

All on the one card above, with the `feature/ada-support` build. The resulting profile was stock V/F curve, max-clock
cap 2250 MHz, memory +1500, power limit 450 W (stock).

| Check | Result |
|---|---|
| Read tools (`card_report`, `card_settings`, `gpu_status`, `limiter`) | answer and match direct NVAPI/NVML reads |
| V/F write drill: one point +15 MHz, readback, `back_to_daily` | readback exact, neighbours untouched, stock restored |
| Driver reset during an XBAR +300 trial | TDR within 2 s, recovered without a reboot (see section 4 on stale session state) |
| `stress_test`, `lab_test`, `tune_memory`, `flatten_curve` / `adjust_curve`, `set_clock_lock`, `adjust_xbar` | run on Ada; findings in sections 1–3 |
| `preview_daily` / `keep_as_daily` and reapply | profile kept and applied by the broker (reapply after a reboot not yet tested) |
| Memtest Vulkan v0.5.0, 20 min, memory +1500 (P0) | 0 errors |
| 3DMark Steel Nomad Stress, 20 loops | 99.63 % frame-rate stability, pass |
| 3DMark Speed Way Stress, 20 loops, final profile | 99.6 %, pass; score −5.1 % against stock for −30 % board power |
| llama.cpp long-context agent soak, 8 h, Qwen3.8-27B, 200k–254k context, MTP off and on | pass: no driver resets, WHEA or bugcheck events; 40/40 recall checks identical |
| Local MoE agent run, Qwen3.8 Flash Next IQ3_XXS, 190k–255k context, 35 min | pass: no events, 3/3 recall checks identical |

Not validated: other RTX 40 models and boards, other drivers, voltage boost, XBAR voltage demand, and fan control
beyond reading.
