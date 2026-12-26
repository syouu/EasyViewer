# 排查记录：CPU 温度在睡眠/低功耗恢复后消失

**日期**：2026-12-26
**现象**：CPU 温度变成 `--°`；日志出现 `[CPU] 读取失败: 输出中未找到温度` / `CLI 读取超时`。GPU 正常。

## 定位过程

1. 检查进程完整性：EasyViewer 进程为 **High**（已不是之前的工作区 Low 标签问题）。
2. 直接以管理员运行 `AMDRyzenMasterCLI.exe -a GetPMTableData`：输出 `Platform init failed`（正常应 1 秒内打印整张 PM 表并含温度）。
3. 服务 `AMDRyzenMasterDriverV29` 状态仍为 `RUNNING`、驱动文件存在。
4. 对照日志时间与 Windows 事件日志，发现 CPU 失败时间与"从低功耗状态恢复"高度吻合：
   - `15:27:34 返回自低功耗状态` → `15:28:58 [CPU] 读取失败`
   - `17:39:17 返回自低功耗状态` → `17:39:13/17` 失败
   - `19:55:12 返回自低功耗状态` → `19:55:10` 失败
   - `21:31:30` 失败（此前 20:49 / 21:00 也有会话切换事件）

结论：**AMD Ryzen Master 驱动在系统睡眠/低功耗切换后进入坏状态**——服务仍显示 RUNNING，但设备初始化失败。

## 为什么不能靠"重启服务"恢复

尝试 `sc stop AMDRyzenMasterDriverV29`（已先结束 EasyViewer 与所有 CLI 进程，排除句柄占用）：

```
STATE : 3 STOP_PENDING   （持续 8 秒以上不退出）
sc start -> 1056 服务的实例已在运行中
```

之后**服务永久卡在 STOP_PENDING**；删除重建也不行（`1072 指定的服务已标记为删除`）。只能重启电脑。

也测试了用改名副本建第二个驱动服务实例：`sc start` 报 `123 文件名、目录名或卷标语法不正确`，不可行。

## 修复

程序监听 `WM_POWERBROADCAST`：

- `PBT_APMSUSPEND`：睡眠前执行 `sc stop AMDRyzenMasterDriverV29`（让驱动不跨睡眠）；
- `PBT_APMRESUMESUSPEND / PBT_APMRESUMEAUTOMATIC`：唤醒后 `sc start`，并再调一次 `Ensure()` 自愈。

代码：`TaskbarBarWindow.WndProc` + `AmdDriverService.StopBeforeSleep()/StartAfterResume()`。

## 注意

- 本次修复前，服务已经被手动 `sc stop` 卡在 STOP_PENDING，**必须重启一次电脑**才能恢复。
- 重启后请验证：① CPU 温度恢复显示；② 睡眠再唤醒后 CPU 温度仍正常。
- 若唤醒后仍失败，日志会有 `[电源]` 与 `[驱动]` 记录；再考虑换 CPU 传感器方案（如桥接 DLL / LHM）。
