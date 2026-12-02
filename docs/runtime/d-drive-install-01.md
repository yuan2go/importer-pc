# D 盘安装预检

安装与修复先检查固定卷、持久 ACL、实际路径以及运行账户的权限。全新路径在受保护祖先下面可以只读预检。确认 Windows 授权后才创建所需目录。已有目录若权限不符、存在链接或挂载点，保留原路径并显示原因。

程序目录、业务数据目录和受保护机器根分别核验。选择数据路径时保持当前实例的目录归属。覆盖安装沿用原数据根、配置和管理密码。

当前安装使用受保护密码文件，维护程序通过 Windows UAC 执行。等待中断时检查当前安装登记。部署步骤及验证范围见[安装生命周期](../design/industrial-lifecycle-01.md)。

早期 Windows 服务登记问题见原[工作包](https://github.com/yuan2go/importer-pc/blob/a9eb0e808a80071bc7e097c46dac31fd5e23343e/docs/archive/work-packages/WP-IPC-D-DRIVE-INSTALL-01.md)。历史验证只对应其来源构建。
