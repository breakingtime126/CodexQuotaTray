# 公共重置数据镜像

客户端匿名按顺序尝试固定来源，任何一个来源成功且数据通过验证后立即结束本轮：

1. 原站 `https://codex-resets.com/api/v1/status`
2. [Cloudflare 公共只读镜像](https://codex-quota-reset-feed.huang-bch.workers.dev/status.json)（从 0.2.53 起）
3. 本仓库 `reset-data` 分支的 [GitHub 镜像](https://raw.githubusercontent.com/breakingtime126/CodexQuotaTray/reset-data/status.json)

原始公共数据来自 [Codex Resets](https://codex-resets.com/api/docs)，不是 OpenAI 官方数据，也不是个人账号的实际重置时间。界面保留来源署名与经过验证的公告链接；第三方预测不保证发生。没有有效预测时只显示有数据的行。

## 同步与有效期

- Cloudflare Worker 每 10 分钟计划运行，通过专用 D1 数据库保存最近一次有效的公共快照。读端仅提供固定 `/status.json`，读请求不会触发上游请求。[部署与测试](../infra/cloudflare-reset/README.md)。
- GitHub Actions `Mirror public reset status` 每小时第 7、17、27、37、47、57 分钟计划运行，也支持手动触发。两个计划都可能排队或延迟，并非实时服务。
- 镜像仅发布经过大小、结构、类型及链接验证的数据；原站 `meta.generated_at` 必须在过去 60 分钟内（未来最多容忍 5 分钟）。网络、限流、过期或格式错误时保留上一次成功结果，不修改成功时间。
- 较旧候选不能覆盖较新公告；同一生成时间但数据冲突时停止发布。Cloudflare 使用数据库条件更新，GitHub 若分支在写入前发生变化则重新读取提交并比较，绝不强制推送。
- `upstreamSuccessAtUtc` 表示镜像最近一次成功读取并验证原始 API 的时间。客户端只接受该时间在过去 60 分钟以内（最多容忍本机时钟落后 5 分钟）的结果；HTTP 缓存响应不会延长有效期。
- 历史 `latest_reset.announced_at` 是事件发生时间，不是镜像新鲜度，过去的重置事件仍可显示。
- 所有地址固定且拒绝重定向，不使用跨来源 ETag／304 缓存。原站数据以 `meta.generated_at` 验证新鲜度，镜像须通过公共镜像协议验证，不将下载时间冒充上游成功时间。
- 每路 HTTP 请求最多 8 秒，每路客户端等待最多 12 秒，三路顺序尝试最多约 36 秒；取消请求后不继续尝试。若外部进程无法及时清理，仍保留进程所有权与文件锁保护，不强行并行绕过。
- 所有来源都失败、过期或无效时隐藏公共行，不影响个人额度、重置卡和 TPS。

## 隐私与运行要求

镜像仅含公共 API 数据、来源和同步时间，不接收用户账号、个人额度或日志。Cloudflare 不需要 GitHub 写入凭证；GitHub 同步任务只使用当前仓库的临时 Actions 权限，不需要个人令牌或更新签名私钥。

客户端优先通过标准位置安装的 PowerShell 7.5+ 读取公开数据；明确缺少或版本不足时使用可信 Windows 系统 curl，不要求安装 PowerShell 7。传输在发起请求前选择，网络请求被拒绝不会触发切换。curl 仅在其实际继承的代理路由与现有系统和程序有效路由相符且无需转发凭据时运行；不修改系统代理、证书、安全软件或公司策略。连接诊断显示各来源的结果、阶段、错误码与传输选择理由，不记录原始响应、路径或凭据。使用前请确认备用来源符合所在网络的访问政策。

GitHub 的公共仓库计划任务可能因长期无活动被停用；维护者应检查 GitHub Actions 与 Cloudflare Cron 实际运行历史。过期保护会避免客户端长期展示停止更新的镜像。
