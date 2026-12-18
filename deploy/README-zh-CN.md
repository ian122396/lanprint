# LanPrint Windows 便携版

## 开始使用

1. 解压整个压缩包到打印主机的本地目录。用平时能访问打印机的 Windows 账户登录。
2. 仅本机使用时，运行 `LanPrint.exe`，打开 `http://127.0.0.1:8787/`。需要让同一局域网的设备连接时，以管理员身份运行 `Start-LAN.cmd`，按实际网段配置 TCP 8787 入站规则。
3. 运行窗口会显示管理员码、普通打印码和访问地址。用管理员码登录，进入「打印设置」勾选要开放的队列。可通过「用户与权限」配置个人账号和用户组。
4. 打印时可以上传 PDF、图片或粘贴文本。预览后选择打印机、页码和份数，再确认提交。

Office 文件转换需要可用的 LibreOffice。可在 EXE 同目录放置 `LibreOffice\program\soffice.com`，或用环境变量 `LANPRINT_SOFFICE` 指向打印主机上安装的 `soffice.com`，然后重启 LanPrint。

升级时先停止 LanPrint，再替换 EXE 并用同一 Windows 账户和原数据目录启动。默认数据目录是 `%LOCALAPPDATA%\LanPrint`。局域网跨子网场景可复用原来使用的启动参数，例如 `--lan --campus`。

「已交给 Windows 队列」表示应用已完成交件。实际出纸情况以打印机为准。
管理员可在「打印设置」为已发现的队列填写打印机内网 IP。保存后 LanPrint 会检测 IPP/IPPS 地址，并查询设备是否支持直接打印 PDF。也可手工填入完整地址。直连时 JPG、JPEG 和 PNG 自动转为单页 PDF，按所选纸张等比居中，默认按 A4 排版。请在打印记录中查看设备任务号和状态。
