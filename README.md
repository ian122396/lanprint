# LanPrint 内网打印台

LanPrint 在装有打印驱动的 Windows 主机上运行。手机和电脑可用浏览器上传文件、预览、选择打印参数，再提交给 Windows 打印队列。

- 支持 PDF、JPG、PNG。配置 LibreOffice 后也可上传 DOCX、PPTX、XLSX。Office 文件转换成 PDF，预览和打印共用同一份 PDF。
- 普通打印码和管理员码分开。管理员可以开放打印队列、设置上传上限和暂停接单。
- 打印机连接异常时，管理员可在「打印设置 → 尝试恢复打印机」将指定队列设为主机当前 Windows 账户的默认打印机。操作本身不会提交打印任务。
- 管理员可在「打印设置」为指定队列填写打印机内网 IP。LanPrint 会探测 IPP/IPPS 地址并验证 PDF 支持和设备 UUID，也接受手填完整地址。直连队列接受 PDF，也接受转换为 PDF 的 Office 文件、粘贴文本和 JPG/JPEG/PNG 照片。打印记录显示设备任务号、设备状态和原因。提交结果不明时标记为「待核对」，由用户核对实际出纸。
- 管理员可在「打印设置 → 用户与权限」中建立个人账号和用户组，为各组指定可用的队列。旧普通打印码可作为共享迁移入口。
- 「粘贴文本」将纯文本按 A4 纵向排版成 PDF，可逐页预览、选页和再次打印。
- 历史记录里的「再次打印」会把仍在保留期内的文件调回为新草稿。已结束任务的文件保留 24 小时，调回权限属于原提交会话。
- 打印机能力查询单独运行并设有超时。驱动响应慢时，已发现的队列会先显示，能力待确认的队列使用驱动默认选项。

## 构建

在有 Windows SDK 和 .NET Framework 4.x 编译环境的 Windows 电脑上，从仓库根目录运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\build.ps1
```

产物为 `dist/LanPrint.exe` 和 `dist/Start-LAN.cmd`。可用 `-Platform x86` 编译 32 位版，也可用 `-OutDir` 指定输出目录。网页资源内嵌在 EXE 中。核心程序以 Windows 10 1803 和 .NET Framework 4.7.2 为兼容目标。Office 功能另需与打印主机兼容的 LibreOffice 运行环境。

## 启动

双击 `LanPrint.exe` 后可从本机访问 `http://127.0.0.1:8787/`。需要局域网访问时，用能访问目标队列的 Windows 账户，以管理员身份运行 `Start-LAN.cmd`。启动窗口会显示访问地址和两个访问码。登录管理员界面，在「打印设置」中勾选需要开放的队列，并按实际网段配置防火墙的 TCP 8787 入站范围。

- `--lan` 启用局域网访问，默认允许打印主机接口所在的子网。`--lan --campus` 可在 `192.168.*.*` 接口上放行来自 `192.168.0.0/16` 的客户端。
- `--data <目录>` 指定数据目录，默认为 `%LOCALAPPDATA%\LanPrint`。`--port <端口>` 可指定端口。`--info` 可查看已初始化数据目录的登录信息。
- 将 LibreOffice 放在 EXE 同目录的 `LibreOffice` 子目录，或将环境变量 `LANPRINT_SOFFICE` 指向实际的 `soffice.com`，例如 `C:\Program Files\LibreOffice\program\soffice.com`。设置后重启 LanPrint 即可启用 Office。

默认网页连接使用 HTTP。从互联网访问时，可在打印主机上部署 HTTPS 网关，或通过 SSH 转发、加密私网访问。打印记录中的「已交给 Windows 队列」表示应用完成了提交，出纸状态以打印机为准。

## 测试与诊断

Office 回归使用合成文档、独立数据目录和模拟打印队列，覆盖文件转换、逐页预览、模拟提交、历史调回及过期检查。在设置好 `LANPRINT_SOFFICE` 的 PowerShell 会话中运行：

```powershell
python -m pip install -r .\tests\requirements.txt
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\build.ps1 -Test -OutDir .\build\test
python .\tests\office-check.py .\build\test\LanPrint.exe
python .\tests\access-text-check.py .\build\test\LanPrint.exe
```

- [Windows 队列诊断](tools/Check-LanPrint-Printers.ps1)读取已安装队列与驱动能力。运行时传入 `-LanPrintPath .\dist\LanPrint.exe`。
- [内网打印机发现](tools/printer-scan.py)用 Python 标准库查询明确指定的内网网段，支持 IPP/IPPS 和 CSV 输出。用 `python .\tools\printer-scan.py --help` 查看用法。

[已实现的需求与后续方向](docs/requirements.md)

## 版本发布

向 GitHub 推送形如 `v0.2.0` 的版本标签后，Windows Release 工作流会编译并发布便携 ZIP、SHA-256 校验文件和发布说明。可用 `docs/releases/<标签>.md` 为某一版本编写说明。

```powershell
git tag -a v0.2.0 -m "LanPrint v0.2.0"
git push origin refs/tags/v0.2.0
```

如需在本机生成同样的便携包，可运行 `./deploy/package.ps1 -Version v0.2.0`。
