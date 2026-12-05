# S3Sharp

自托管的 S3 兼容对象存储：单个 .NET 进程同时提供 S3 数据面、STS 临时凭据和 Web 控制台，元数据存 SQLite，对象数据存本地文件系统。

本文分四部分：**公开读**的配置与判定规则、与 AWS S3 官方实现的**差异及影响**、凭据的**失效机制**（预签名 URL 何时被拒、STS 会话何时死掉）、以及**清理与维护**的实际边界。

## 公开读（桶策略 + 匿名访问）

没有 ACL，公开访问靠**桶策略**。`?policy` 的 GET/PUT/DELETE 已实现，控制台编辑的也是同一份策略。

给 `photos` 桶开公开读（`aws s3api put-bucket-policy --bucket photos --policy file://public.json`）：

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Principal": "*",
      "Action": "s3:GetObject",
      "Resource": "arn:aws:s3:::photos/*"
    }
  ]
}
```

之后 `curl http://host:5000/photos/cat.jpg` 不带任何签名就能拿到对象，浏览器、`<img>`、CDN 回源都可直接用。

**匿名能做什么**：`GetObject`、`HeadObject`、`ListObjects`（V1/V2）、`ListObjectVersions`、`HeadBucket`、`GetBucketLocation`。其余动作——`PutObject`、`DeleteObject`、`CopyObject` 以及各类 `?` 子资源——即使策略写了 `Allow` 也一律 403。这是与 S3 的刻意差异：匿名写会把桶变成公开投放点。

**与 S3 一致的判定规则**：

- 语句的 `Principal` 必须是 `"*"`（`{"AWS": "*"}` 同样算）；写具体 ARN、或干脆不写 `Principal` 的语句，匿名不匹配。
- `Deny` 优先于 `Allow`。
- 对象不存在时，没有 `s3:ListBucket` 权限返回 403 `AccessDenied`，有列举权限才返回 404 `NoSuchKey`——匿名无法靠 404/403 探测 key 是否存在。
- 桶不存在、策略不存在、无权限，一律 403，不泄露桶是否存在。

**一处 fail-closed 的偏差**：策略中只要出现 `Condition`（例如 `IpAddress`），整份策略对匿名请求都不生效，直接 403。条件无法在数据面求值，忽略它会把"只允许内网"悄悄放大成"对所有人开放"。需要按来源限制时用签名访问，或在反向代理上做。

没有签名但带了 `x-amz-security-token` 的请求按坏签名处理（403），不会降级成匿名。

## 与 AWS S3 的差异

S3Sharp 的目标是"单机自托管、够用的 S3 子集"，不是行为等价的兼容实现。下面按**会不会咬到你**排序，每条给差异、影响和规避方式。判断依据是代码，不是 AWS 文档。

### 一、会改变客户端结果的差异

**1. 生命周期规则只存不执行**

控制台可以增删改 `lifecycle_rule`，但数据面 `?lifecycle` 返回 501，仓库里也没有任何执行器——规则永远不会删对象。

- 影响：配了"30 天后过期"什么都不会发生，磁盘不会自动回收；把合规留存策略托付给它是不安全的。
- 规避：外部 cron 调 `DeleteObjects`，或用控制台的批量删除。

**2. 没有版本控制**

`BucketVersioning` 恒为 `Off`，对象版本恒为 `"null"`，`ListObjectVersions` 把每个 key 报成一个当前版本（`IsLatest=true`）。版本暂停、删除标记都不存在。

- 影响：覆盖写即永久丢弃旧内容，无法恢复误删；`mc version enable`、`rclone --s3-versions` 这类按版本同步的功能不可用；客户端按 versionId 删改只会落到当前版本。
- 规避：需要快照就自己留副本（复制到另一个 key/桶）。

**3. 有桶策略与匿名只读，没有 ACL**

`?policy` 的 GET/PUT/DELETE 已实现（`bucket_policy` 表），未签名请求按桶策略判定，详见上文"公开读"。`?acl`、`?publicAccessBlock` 仍是 501，`x-amz-acl` 与 `x-amz-grant-*` 头被忽略——`x-amz-acl: public-read` **不会**让对象公开，必须写桶策略。

- 影响：公开读、CDN 匿名回源可用；但匿名**只能读**，写操作即使策略允许也 403；策略中的 `Condition` 对匿名一律不生效（fail closed）；对象级 ACL 不受支持。
- 规避：需要公开写时让客户端用自己的 key，或由后端中转；需要按 IP 限制时在反向代理上做。

**4. 没有 CORS**

`?cors` 返回 501，`OPTIONS` 预检请求也返回 501。

- 影响：浏览器里直接 `PUT`/表单直传会因预检失败而不可用；Web 控制台走同源后端代理，所以控制台本身不受影响。也不支持 presigned POST 表单上传。
- 规避：让浏览器把文件传到自己的后端，再由后端用 SDK 上传。

**5. `UploadPartCopy` 不支持，且 `x-amz-copy-source` 在分片上传里被静默忽略**

`PUT /{key}?partNumber=N&uploadId=...` 带上 `x-amz-copy-source` 时，服务端把它当普通 `UploadPart` 处理：请求体（通常是空的）被存成第 N 片，不报错。

- 影响：跨桶复制大对象的客户端可能拼出 0 字节或错误内容的片段；整对象 `CopyObject` 是好的，但 AWS 规定单次 `CopyObject` 上限 5 GiB，超过就必须 `UploadPartCopy`——这里没有可用路径，只能"下载再上传"。
- 规避：>5 GiB 的跨桶复制走客户端流式转发。

**6. 没有多段上传的最小分片校验**

`CompleteMultipartUpload` 只检查：分片非空、`partNumber` 严格递增、ETag 与已上传分片一致。AWS 要求"除最后一片外每片 ≥ 5 MiB"，这里不检查。

- 影响：宽容的一面是不会因为 4 MiB 中间片失败；代价是客户端如果把分片切得很小，会产生海量 part 文件（每个 part 一个文件、一次 fsync），写放大明显。
- 规避：客户端按 8–64 MiB 切分。

**7. StorageClass 只是记录**

`x-amz-storage-class` 原样存进元数据并回显，不校验取值，也没有分层、取回、解冻、最小存储时长计费。

- 影响：写 `GLACIER`/`DEEP_ARCHIVE` 会"成功"，但对象永远立即可读，永远不延迟；工具据此推断存储类型会得到错觉。

**8. checksum 只有写的一半**

- 写入侧强校验：`x-amz-checksum-crc32/-crc32c/-crc64nvme/-sha1/-sha256`（header 与 aws-chunked trailer 两种形式都验），以及 `Content-MD5`（仅 `PutObject`/`UploadPart`）。
- 缺失：`GET`/`HEAD` 不回任何 `x-amz-checksum-*`，不支持 `x-amz-checksum-mode`；`DeleteObjects` 与 `CompleteMultipartUpload` 不校验 MD5。

影响：`aws s3api get-object --checksum-mode ENABLED` 拿不到校验值，依赖读侧校验的备份工具会退化成只比 ETag（单分片对象 ETag 就是 MD5，够用；多分片不是）。

### 二、行为细节差异

| 差异 | 后果 |
| --- | --- |
| 多段 `Range: bytes=0-9,20-29` 被忽略 | 返回 200 全量，不是 206 多段 |
| `If-Range` 未实现 | 带 `If-Range` 的 `Range` 请求照常返回 206 |
| 凭据 scope 里的 region 不校验 | 客户端填任意 region 都能通过签名 |
| `max-keys` 超过 1000 | 夹紧到 1000，不报错 |
| 桶名略严于 AWS | 额外拒绝 `xn--`/`sthree-` 前缀、`-s3alias`/`--ol-s3` 后缀 |
| 无 SSE（SSE-S3/KMS/C） | `?encryption` 501，`x-amz-server-side-encryption` 被忽略，数据明文落盘 |
| 无事件通知、复制、日志、清单、分析、指标、ObjectLock、legal-hold、retention、restore、select、torrent、attributes、桶/对象 tagging、静态网站 | 对应子资源一律 501 |
| 多分片对象 ETag = `MD5(各片 MD5 拼接)-N`，单分片 = MD5 | 与 AWS 一致，`CopyObject` 也继承源 ETag 不重算 |
| 对象 key 上限 1024 UTF-8 字节 | 与 AWS 相同；且 key 不参与磁盘路径，所以 Windows 保留名（`CON`、`NUL`）、大小写、尾随点空格都不会出问题——这点比本地模拟器宽容 |

### 三、部署与规模差异

**单进程、单实例。** `metadata.db.lock` 以 `FileShare.None` 独占元数据目录，第二个进程启动即报错。这个锁只在启动自检里获取，把 `EnableStartupSelfCheck` 关掉等于连锁一起关掉；而且锁的粒度是元数据目录，两个进程用同一 `DataDirectory`、不同 `MetadataPath` 仍能同时启动并争抢同一棵 `objects/`。

**拒绝网络盘。** UNC 路径与映射网络盘默认直接拒绝启动，因为 SQLite 的 WAL 文件锁在 SMB/NFS 上不可靠。`AllowNetworkDataDirectory=true` 能强开，但一致性保证随之失效。结论：不能把数据目录放在 NAS 上做"共享存储多实例"。

**不能水平扩展。** 容量、吞吐、并发都压在一台机器一个进程上：SQLite 是单写者，元数据提交只能串行，大目录是另一个瓶颈——磁盘布局是 `objects/<桶名哈希前 4 字节>/<objectId>/`，桶内不再分片，单个桶的对象数就等于单个目录的条目数，百万级后 NTFS/ext4 目录操作会明显退化。

**多分片对象读回要整体进内存。** 单分片对象直接流式发送文件；多分片对象会把每片读进内存、逐片校验 SHA-256、再拼成一个 `MemoryStream` 返回。读一个 2 GiB 的多分片对象需要对象大小量级的内存（峰值可达两倍以上）。能存多大不取决于磁盘，取决于进程内存。

**崩溃一致性是单向的。** 写对象是"先写文件与 `xl.meta`，再提交元数据行"，删对象是"先删行，再删文件"。所以崩溃的坏状态只会是**不可见的孤儿 blob**（行没了文件还在、或目录写了一半没提交行），正常路径不会出现"有行无文件"。但仓库里**没有任何孤儿扫描、数据 scrub 或修复通道**：没有后台任务去遍历 `objects/` 与元数据对齐，也没有"以行为准补文件 / 以文件为准补行"的入口。孤儿会永久占盘，只能手工清理。

出现"有行无文件"只有两种原因：外部删除/磁盘故障，或备份没做同一时间点。读时会报 `XlObjectNotFoundException`，需要人工介入。

**没有备份/导出接口。** 没有 CLI 子命令、没有控制台导出、没有 `VACUUM INTO` 之类。只能冷备整个数据目录，且元数据库与 `objects/` 必须同一时间点，因为行和 blob 分开存。

**删除桶必须为空**（数据面返回 `BucketNotEmpty`）；控制台的 `force=true` 会逐页删光对象再删桶，但存在未完成的分片上传时会先被挡住。

### 四、认证差异

- 只支持 **SigV4**（header 与 presigned query），不支持 SigV2（`AWSAccessKeyId`/`Signature`）。
- `aws-chunked` 是完整支持的：chunk 签名链、`x-amz-trailer-signature`、trailer checksum 全部校验，所以 AWS SDK 的流式校验上传能直接用。
- 未签名请求按**匿名身份**处理：只有桶策略里 `Principal: "*"` 允许的读操作才放行，其余 403 `AccessDenied`。
- 会话策略只约束数据面动作；`AssumeRole`/`GetSessionToken` 固定要求 root key，`GetCallerIdentity` 两者都可。

### 五、静默忽略清单

下面这些请求头/参数**不报错也不生效**，排查问题时最容易踩：

`x-amz-acl`（含 `public-read`，公开访问请写桶策略）、`x-amz-grant-*`、`x-amz-tagging`、`x-amz-website-redirect-location`、`x-amz-server-side-encryption*`、`x-amz-checksum-mode`（GET 侧）、`If-Range`、`UploadPart` 上的 `x-amz-copy-source`、逗号分隔的多段 `Range`。

### 六、客户端可用性速查

| 场景 | 结论 |
| --- | --- |
| `mc mirror`/`s3cmd`/`rclone` 的普通上传下载、列举、删除 | 可用（V1 与 V2 列举都支持） |
| 服务端复制 ≤ 5 GiB | 可用（`CopyObject`） |
| 服务端复制 > 5 GiB | 不可用（无 `UploadPartCopy`） |
| `sql`、`version`、`ilm`、`tag` 相关子命令 | 不可用（501 或规则不执行） |
| `mc anonymous set download`（写桶策略） | 可用（`?policy`），见"公开读" |
| 浏览器跨域直传、presigned POST | 不可用（无 CORS） |
| 公开读 / CDN 匿名回源 | 可用（桶策略 + `s3:GetObject`，仅读） |
| 多实例 / 共享 NAS / 水平扩展 | 不可用（单实例锁 + 拒绝网络盘） |
| `aws sts get-caller-identity` | 可用（探活推荐） |

## 清理与维护

这里只做两件定期清理，其余都要人工。

| 任务 | 清理什么 | 间隔 | 配置 |
| --- | --- | --- | --- |
| `StsSessionCleanupService` | `sts_session` 里 `expires_at_ms <= now` 的行 | 5 分钟 | `S3SharpOptions.StsSessionCleanupInterval` |
| `AuditRetentionService` | 早于保留窗口的审计事件（保底留 1000 条） | 1 小时 | `EnableAuditRetention`（默认 **false**）、`AuditRetentionDays`=90、`AuditRetentionKeepMinimum`=1000、`AuditRetentionSweepInterval` |

### 待补齐的清理能力（已列入计划）

下面五项现在都没有，是后续要做的。优先级按"不做的后果"排：P0 会导致磁盘只涨不降，P1 影响运维体验，P2 是锦上添花。

| 优先级 | 能力 | 现状 | 计划做法 |
| --- | --- | --- | --- |
| P0 | 对象过期执行器 | `lifecycle_rule` 表能写，数据面 `?lifecycle` 501，无任何执行器 | 新增 `LifecycleExpirationService`（1 小时一轮，可配）：按 `expiration_days` + `filter_prefix` 分页扫 `object` 表，命中 `last_modified_ms` 超期的行按批删除（先删行、再删 blob），删除走审计。还要决定"规则改了之后已过期对象是否立即清"——按下一轮扫描即可 |
| P0 | 未完成分片回收 | 没有 `AbortIncompleteMultipartUpload`，part 永久占盘，还会挡住删桶 | 新增 `MultipartAbortService`：扫 `multipart_upload` 表，`initiated_at_ms` 超过阈值（默认 7 天，可配）的 upload 走一次 `AbortAsync`，同时删 part 目录；顺带把"删桶前的未完成上传检查"从硬失败改成可选自动清理 |
| P1 | 孤儿 blob 回收 | 崩溃只会留不可见孤儿目录，无扫描、无修复入口 | 新增 `OrphanSweepService`（默认关，手动触发）：遍历 `objects/` 与元数据比对，只删"元数据里不存在 **且** mtime 超过宽限期（建议 24 小时）"的目录，避免和正在写入的新对象竞争；两阶段（先出报告、再删） |
| P1 | 元数据库维护 | 无 `VACUUM`、无显式 checkpoint、无 `PRAGMA optimize` | 启动时与每日跑 `PRAGMA optimize`；定期 `PRAGMA wal_checkpoint(TRUNCATE)` 控制 WAL 体积；`VACUUM` 不放在后台（会锁库），改为运维命令：停服后 `sqlite3 metadata.db "VACUUM;"`，或提供"`VACUUM INTO` 新库再切换"的离线脚本 |
| P2 | 对象数据 scrub | 无后台校验；多分片对象读取时才验每片 SHA-256，单分片完全不验 | 可选：按桶抽样读回并比对清单里的哈希，只出报告不自动删 |

在这些服务落地之前，需要定期回收空间时的最小做法：停服 → 备份整个数据目录 → `sqlite3 metadata.db "VACUUM;"` → 人工清理 `objects/` 下没有对应行的目录 → 启服。

## 预签名 URL

### 有效期

| 项 | 值 | 位置 |
| --- | --- | --- |
| 最短有效期（控制台接口） | 60 秒 | `ConsoleEndpoint.Presign.cs` |
| 默认有效期（控制台接口） | 3600 秒 | 同上 |
| 最长有效期（协议上限） | 604800 秒（7 天） | `SigV4PresignedRequest.MaxExpiresInSeconds` |

- 控制台 `POST /api/console/buckets/{bucket}/objects/presign-download` 与 `presign-upload` 的 `expiresSeconds` 会被**夹紧**到 `[60, 604800]`，不会报错。
- 客户端自行生成（SDK `GetPreSignedURL`）的 URL 不受夹紧，越界直接拒绝。
- 有效期完全由 URL 自带的 `X-Amz-Date + X-Amz-Expires` 决定，是从签发时刻起算的**绝对窗口**，不随使用次数滑动。

### 失效判定

每次请求都会重新验一遍，按下面的顺序短路返回：

| 条件 | HTTP | 错误码 |
| --- | --- | --- |
| `X-Amz-Expires` 缺失、≤ 0 或 > 604800 | 400 | `AuthorizationQueryParametersError` |
| `X-Amz-Date` 比服务器时钟超前 15 分钟以上 | 403 | `RequestTimeTooSkewed` |
| `now > X-Amz-Date + X-Amz-Expires`（已过期） | 403 | `AccessDenied` |
| 任一签名参数被改动、`X-Amz-Signature` 不匹配 | 403 | `SignatureDoesNotMatch` |
| 签名所用的 access key 已不存在 | 403 | `InvalidAccessKeyId` |
| 签名所用的 access key 已被禁用或已到期 | 403 | `AccessDenied` |
| 签名用的是 STS 临时凭据，且会话已过期 | 403 | `ExpiredToken` |
| 签名用的是 STS 临时凭据，且会话已被删除 | 403 | `InvalidToken` |

预签名只检查“太超前”（`X-Amz-Date` 领先服务器 15 分钟以上），不检查“太旧”：是否过期完全由 `X-Amz-Date + X-Amz-Expires` 决定，所以签发端慢几分钟只会让窗口提前结束，不会报时间错误。验签逻辑在 `SigV4Verifier.VerifyPresigned`，错误映射在 `S3RequestAuthenticator`。

### 撤销

预签名 URL 是自包含的，服务端不保存任何 URL 记录，因此**没有逐个撤销的接口**。让它提前失效只有两条路：

1. 删除或禁用签发它的 access key——下一个请求立刻失败，不需要等窗口结束。
2. 轮换该 key 的 secret——旧 URL 的签名随即对不上（`SignatureDoesNotMatch`）。

控制台签发的 URL 固定使用**第一个可用的 root key**，所以对 root key 做上述任一操作，会一次废掉控制台签出的全部链接。

### 与 STS 的关系

终端用户用临时凭据签出的预签名 URL，其寿命是**两者取短**：URL 的 `X-Amz-Expires` 可以填满 7 天，但会话一到期，请求就在验签之前被 `ExpiredToken` 拦下。会话是没有滑动续期的，所以这类 URL 的实际上限就是会话的剩余时间。

## STS 临时会话

三个 Query API 动作：`AssumeRole`、`GetSessionToken` 用来签发会话，返回的 access key 以 `ASIA` 开头、共 20 位，配 40 位 secret 和随机 session token，三者一同落在 `sts_session` 表里；`GetCallerIdentity` 只回答“我是谁”，不签发任何东西，因此也没有有效期可言，静态密钥和临时凭据都可以调用它（这是 `aws sts get-caller-identity` 能当连通性探活用的原因）。

### 有效期

| 动作 | 默认 | 允许范围 | 越界时 |
| --- | --- | --- | --- |
| `AssumeRole` | 3600 秒 | 900–43200 秒（15 分钟–12 小时） | 400 `ValidationError` |
| `GetSessionToken` | 3600 秒 | 900–129600 秒（15 分钟–36 小时） | 400 `ValidationError` |

`Expiration` 就是 `签发时刻 + DurationSeconds`，不存在续期或刷新动作：到点即废，只能重新申请。

`AssumeRole` 由 root key 签发时**必须**带会话策略（`Policy`），否则直接 403 `AccessDenied`——root 本身无边界，不带策略的会话等同于 root。`GetSessionToken` 是刻意的例外，它就是不设策略的“本身份”会话。

### 失效判定

会话是否有效在**每个数据面请求上**重新判定（`S3RequestAuthenticator`），不依赖任何后台任务：

| 条件 | HTTP | 错误码 |
| --- | --- | --- |
| `now >= expires_at_ms`（会话到期） | 403 | `ExpiredToken` |
| token 不存在（拼错、已清理、已被删除） | 403 | `InvalidToken` |
| token 与签名使用的 access key 不匹配 | 403 | `InvalidToken` |
| 父 access key 已被删除 | 403 | `AccessDenied` |
| 父 access key 已被禁用 | 403 | `AccessDenied` |
| 父 access key 本身已到期 | 403 | `AccessDenied` |
| 已用临时凭据调 `AssumeRole`/`GetSessionToken` 换取新会话 | 403 | `AccessDenied` |

其中两类需要单独说明：

- **父密钥联动撤销**：会话永远不比它的父密钥活得久。禁用或删除一个静态 key，它签出的所有会话立刻失效，不需要遍历、也不需要等待过期窗口。
- **禁止链式**：临时凭据不能再换临时凭据。STS 端点验完临时凭据的签名后会直接拒绝，避免会话无限延长。

### 清理

`StsSessionCleanupService` 默认每 5 分钟删除一次 `expires_at_ms <= now` 的行（`S3SharpOptions.StsSessionCleanupInterval` 可调）。清理只回收空间，与安全无关——过期会话在每请求判定时就已经被拒绝，清扫迟一轮不会给出任何访问。

有一个可观察的副作用：会话过期后、被清扫前，用它的请求报 `ExpiredToken`；行被删掉之后，同样的请求改报 `InvalidToken`。两者都是 403。

### 撤销

同样没有“列出并踢掉会话”的 HTTP 接口，`MetadataStore.DeleteStsSessionAsync` 只在内核层可用。实际可用的撤销手段：

1. 禁用或删除父 access key——立即生效，连带废掉该 key 签出的全部会话。
2. 等会话自然到期（`GetSessionToken` 最长 36 小时，`AssumeRole` 最长 12 小时）。

## 时钟

所有有效期比较都使用服务器自己的 `TimeProvider`，客户端只通过 `X-Amz-Date` 参与：

- 头部签名的请求，时间戳与服务器相差超过 **15 分钟**即拒绝（`SigV4VerificationOptions.MaxClockSkew`）。
- 预签名 URL 的有效窗口以 `X-Amz-Date` 为起点，因此**签发端的时钟偏差会整体平移窗口**：签发机器慢 10 分钟，链接就提前 10 分钟失效；快 10 分钟则把窗口整体后移，但超前超过 15 分钟会直接以 `RequestTimeTooSkewed` 拒绝。

部署时请保证 NTP 正常；客户端与服务端偏差控制在几分钟内，否则会看到大量 `RequestTimeTooSkewed`。

## 可配置项

| 配置 | 默认 | 说明 |
| --- | --- | --- |
| `S3SharpOptions.StsSessionCleanupInterval` | 5 分钟 | 过期会话行的清扫间隔，仅影响存储回收 |

其余数字（7 天上限、15 分钟时钟容差、60 秒下限、活动时长范围）是协议常量，写在代码里，不通过配置调整。
