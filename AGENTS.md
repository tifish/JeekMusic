# 项目协作约定

## Windows 客户端实例

- 每次修改并验证后，直接结束原有日常客户端进程，再启动包含本次修改的新版本供用户测试。
- 区分测试实例与最终交付实例：
  - 跑测试或临时验证时，在当前命令会话 / exebox 中使用独立数据目录（`JEEKMUSIC_DATA`）隔离运行客户端，不干扰用户主桌面，结束后自动清理。
  - 最终交付给用户的 Windows 日常客户端（`bin\JeekMusic.exe`）**必须运行在用户主桌面并脱离代理命令的 Job Object**：禁止直接用 `Start-Process`、`cmd /c start` 或直接执行 exe 拉起，必须调用 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File desktop\tools\launch-daily.ps1`（需要重启时加 `-StopExisting`），**并在该启动命令退出后的下一条独立命令中**复查 `bin\JeekMusic.exe` 进程仍然存活且局域网服务端口正常监听，确认无误后再回复用户。

## Windows MCP 维护

- MCP 变更须同步更新工具描述、参数 Schema、`desktop/docs/mcp.md` 及相关验证。
- 尽量保持现有调用向后兼容，必要的接口变更须在 `desktop/docs/mcp.md` 中明确记录。
