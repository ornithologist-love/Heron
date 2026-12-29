---
type: guide
covers: [Runtime/Program.cs, Runtime/Web/WebHost.cs, Runtime/Web/WebProduct.cs]
---

# 远程会话与 Linux Host

## 执行位置

工作区、会话、工具和权限由目标 Host 持有。连接远程页面后，命令使用该进程所在机器或容器的用户、文件系统和 `PATH`。排查工具缺失时，先核对目标 Host 返回的环境及工作区，再检查该环境中是否安装了工具。挂载目录不会同时引入宿主机的可执行文件和权限。

## 启动与重连

1. 在目标环境按[宿主契约](../architecture/HOST-INTEGRATION.md#h2-启动参数)启动 `Heron.AI.MAF`，使用独立的 `stateDir` 和监听端口。运行包与可写状态分开，保持标准输入打开。
2. 读取 `ready` 回执中的地址。远程入口按 Host、工作区 ID 和会话 ID 找回原会话，不按目录名配对。关闭标准输入会触发服务退出，常驻进程的生命周期由部署方管理。
3. SSH 或手机入口、机器登记、认证、重连和服务部署由[接入插件](../architecture/extensions.md)及其服务端提供。宿主 ID 只选择实现，机器访问权限由接入方校验。
