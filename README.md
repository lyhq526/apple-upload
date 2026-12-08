# IPA Release Desk

Windows 11 x64 的 App Store Connect 工具。运行 `dist\IpaReleaseDesk.exe` 即可，无需另装 .NET。工具接收已经为 App Store 分发签名并导出的 iOS IPA。

## 账号档案

在窗口顶部点「新建」，为不同的 Apple 账号或团队分别建档。修改会自动保存；从下拉框切换时，会恢复该档案的认证方式、密钥或 App 专用密码、文件路径和构建信息。也可以重命名或删除档案。

选择 `.p8` 后，档案会保留加密副本，原始文件移走后仍可登录。IPA 和描述文件默认保存路径；点击「保留文件副本」会把 IPA 和可用的 `AppStoreInfo.plist` 复制到本机应用数据目录，当前档案随后使用这些副本。删除档案会删除该档案的本机副本。

档案使用当前 Windows 用户的 DPAPI 加密，保存在 `%LOCALAPPDATA%\IpaReleaseDesk\profiles.dat`。账号档案不会同步到其他设备或 Windows 用户。文件副本保存在同一目录下的 `files`，它们是普通文件。

## 应用工作台

配置 API Key 后，在「应用工作台」左侧查看该密钥有权访问的应用，可按名称或 Bundle ID 搜索。选择应用后查看 iOS 版本历史、发布方式、商店文案和本地化资料。「商店上架」结合 Apple 的版本状态和地区可用性判断；权限不足时会注明地区未确认。页面的创建日期和最早可发布日期不是实际发布日期。

再次提交已发布应用的更新时，需要为新版填写公开的「此版本的新内容」（最多 4,000 字符）；首次发布没有此字段。审核员备注只有 Apple 审核团队能看到（最多 4,000 UTF-8 字节）。Apple 要求在其中具体说明新增功能及产品改动，可以一并写明测试步骤和特殊访问要求。审核联系资料和需要的测试账号仍在 App Store Connect 配置。

在 iOS 版本区点击「新增版本」，输入与 IPA 一致的版本号。工具会在当前应用下创建草稿，默认手动发布，并选中新版本。创建草稿不会上传 IPA、提交审核或发布。新增版本需要有相应 App 权限的账户持有人、管理员或 App 管理员的 API Key；如果 Apple 不允许创建（例如先前的版本还不能创建更新），请按 Apple 返回的信息处理已有版本。

公开更新说明按版本和语言分别保存，审核员备注按版本保存。保存文案不会触发送审。已读取的版本可通过「使用此版本」带入「上传与提审」，再选择构建、核对并提交。

## API Key（推荐）

1. 在 App Store Connect 的「用户和访问」中生成 API Key，下载 `.p8`，记下 Key ID。团队密钥还需要 Issuer ID；个人密钥请选择「个人 API Key」。
2. 把 IPA 拖进「上传与提审」的文件卡片，或点击「选择 IPA」。工具会读取 Bundle ID、版本号和构建号；填写密钥后，再点击「上传 IPA」。工具按 IPA 的 Bundle ID 匹配 App Store Connect 中已有的应用。
3. Apple 接收上传后还需要处理。点击「刷新构建状态」，等待状态变为 `VALID`。如果已在别处上传，也可填写 Bundle ID、版本号和构建号，直接查询或提审。
4. 用「新增版本」或 App Store Connect 创建对应的 iOS 版本，再在 App Store Connect 完成截图、审核信息、出口合规等 Apple 要求的资料。构建可用后，点击「提交审核」，核对并确认。该操作会将构建绑定到已有版本，然后提交审核；发布方式使用该版本的设置。

上传所需角色通常为账户持有人、管理员、App 管理员或开发者；提审需要账户持有人、管理员或 App 管理员。个人密钥使用其用户的角色与应用权限。JWT 和 Apple 登录会话不会保存到磁盘。

## Apple 账户 + App 专用密码

这个模式仅上传。如需提审，切回「API Key」。先安装 Apple 官方 Windows Transporter，在 Apple 账户中生成 App 专用密码。选择 IPA，以及使用 `xcodebuild -exportArchive` 导出时生成、与 IPA 对应的 `AppStoreInfo.plist`。工具默认在 IPA 同目录寻找此文件，也可手动指定。账户属于多个团队时，可填写 Provider Short Name。默认安装位置未被识别时，选择 `iTMSTransporter.cmd`。

## 构建

在 Windows 上通过 .NET 10 SDK 执行：

```powershell
dotnet publish .\IpaReleaseDesk.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o .\dist
```

Apple 官方文档：[上传构建版本](https://developer.apple.com/help/app-store-connect/manage-builds/upload-builds/)、[API 密钥](https://developer.apple.com/help/app-store-connect/get-started/app-store-connect-api/)、[生成 API JWT](https://developer.apple.com/documentation/appstoreconnectapi/generating-tokens-for-api-requests)、[提交审核](https://developer.apple.com/help/app-store-connect/manage-submissions-to-app-review/submit-an-app/)、[Transporter 用户指南](https://help.apple.com/itc/transporteruserguide/en.lproj/static.html)、[App 专用密码](https://support.apple.com/102654)。
