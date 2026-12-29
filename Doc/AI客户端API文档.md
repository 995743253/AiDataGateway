# AiDataGateway AI 客户端 API 文档

## 1. 文档范围

本文档面向连接 AiDataGateway 的 AI 编程助手、Agent 或本地适配器。

当前版本同时提供本地 HTTP/JSON API 和 MCP Streamable HTTP Server：

```text
Base URL: http://127.0.0.1:5127
MCP URL:  http://127.0.0.1:5127/mcp
```

MCP 客户端配置、工具 Schema 和调用示例见 [MCP Server 接入说明](./MCP服务器接入说明.md)。MCP 与 HTTP API 使用同一套 OAuth2 Scope、SQL 策略、表黑名单、行数限制和人工审批链路。

AI 客户端只应使用以下业务能力：

- 获取可用数据源；
- 按项目编号获取关联的数据库、日志源与监控节点；
- 读取本机 NLog、Seq 或远程 Agent 结构化日志；
- 读取项目服务器状态指标；
- 校验 SQL；
- 执行只读查询；
- 提交写操作审批单。

审批、用户管理、OAuth 客户端管理和数据源管理接口不得暴露为 AI 工具。

## 2. 鉴权

### 2.1 获取 Access Token

使用初始化或管理员页面生成的 `client_id` 和 `client_secret` 调用：

```http
POST /connect/token HTTP/1.1
Host: 127.0.0.1:5127
Content-Type: application/x-www-form-urlencoded

grant_type=client_credentials&client_id=<CLIENT_ID>&client_secret=<CLIENT_SECRET>&scope=gateway.datasource.read%20gateway.query.execute%20gateway.change.submit%20gateway.logs.read%20gateway.metrics.read
```

默认 Scope：

| Scope | 用途 |
|---|---|
| `gateway.datasource.read` | 读取对 AI 可见的数据源列表 |
| `gateway.query.execute` | 执行只读 SQL |
| `gateway.change.submit` | 提交写操作审批单 |
| `gateway.logs.read` | 按项目读取本机 NLog、Seq 或远程 Agent 日志 |
| `gateway.metrics.read` | 按项目读取服务器状态指标 |

AI 默认不具备 `gateway.change.approve` 或 `gateway.admin`。

> Client Secret 是 Base64 字符串，可能包含 `+`、`/` 和 `=`。必须使用标准表单编码，不能直接拼接未编码的请求字符串，否则 `+` 可能被解析为空格。

使用 curl：

```bash
curl -X POST "http://127.0.0.1:5127/connect/token" \
  -H "Content-Type: application/x-www-form-urlencoded" \
  --data-urlencode "grant_type=client_credentials" \
  --data-urlencode "client_id=<CLIENT_ID>" \
  --data-urlencode "client_secret=<CLIENT_SECRET>" \
  --data-urlencode "scope=gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read"
```

使用 PowerShell：

```powershell
$tokenResponse = Invoke-RestMethod `
  -Method Post `
  -Uri "http://127.0.0.1:5127/connect/token" `
  -ContentType "application/x-www-form-urlencoded" `
  -Body @{
    grant_type    = "client_credentials"
    client_id     = $env:AI_GATEWAY_CLIENT_ID
    client_secret = $env:AI_GATEWAY_CLIENT_SECRET
    scope         = "gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read"
  }

$accessToken = $tokenResponse.access_token
```

典型响应：

```json
{
  "access_token": "<ACCESS_TOKEN>",
  "token_type": "Bearer",
  "expires_in": 3600,
  "scope": "gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read"
}
```

`expires_in` 以服务端实际响应为准。客户端应缓存 Token，并在过期或收到 401 后重新申请。

### 2.2 携带 Token

除健康检查外，本文档中的业务请求均应携带：

```http
Authorization: Bearer <ACCESS_TOKEN>
```

不要把 Client Secret 发送给业务 API，也不要将 Secret 放入大模型上下文。

## 3. 接口总览

| 方法 | 路径 | 鉴权要求 | 用途 |
|---|---|---|---|
| `GET` | `/api/health` | 无 | 检查网关是否运行 |
| `GET` | `/api/gateway/datasources` | `gateway.datasource.read` | 获取可用数据源 |
| `GET` | `/api/gateway/projects/{projectCode}` | `gateway.datasource.read` | 按项目编号获取数据库、日志源和监控节点标识 |
| `POST` | `/api/gateway/logs/query` | `gateway.logs.read` | 查询项目关联的结构化日志 |
| `GET` | `/api/gateway/projects/{projectCode}/metrics` | `gateway.metrics.read` | 查询项目关联的服务器指标 |
| `POST` | `/api/gateway/sql/validate` | Bearer Token | 分析 SQL 风险 |
| `POST` | `/api/gateway/query` | `gateway.query.execute` | 执行只读 SQL |
| `POST` | `/api/gateway/changes` | `gateway.change.submit` | 提交写操作审批单 |
| `GET` | `/api/platform/connections` | `gateway.platform.read` | 列出已启用的平台连接 |
| `GET` | `/api/platform/apis?connectionId=GUID&keyword=&kind=Read` | `gateway.platform.read` | 检索平台接口目录 |
| `GET` | `/api/platform/apis/describe?connectionId=GUID&operationId=` | `gateway.platform.read` | 查看平台接口参数与请求/响应结构 |
| `POST` | `/api/platform/read` | `gateway.platform.read` | 调用分类为 Read 的平台接口 |
| `POST` | `/api/platform/changes` | `gateway.platform.change.submit` | 提交平台写操作审批单 |
| `GET` | `/api/platform/changes/{id}` | `gateway.platform.read` 或 `gateway.platform.change.submit` | 查询平台审批单状态 |

## 4. 健康检查

```http
GET /api/health
```

响应：

```json
{
  "status": "ok",
  "version": "1.0.0.0"
}
```

调用示例：

```bash
curl "http://127.0.0.1:5127/api/health"
```

## 5. 获取可用数据源

```http
GET /api/gateway/datasources
Authorization: Bearer <ACCESS_TOKEN>
```

响应示例：

```json
[
  {
    "id": "11111111-1111-1111-1111-111111111111",
    "key": "customer-a-dev",
    "name": "Customer A Development",
    "provider": 2,
    "accessMode": 3
  },
  {
    "id": "22222222-2222-2222-2222-222222222222",
    "key": "customer-a-prod",
    "name": "Customer A Production",
    "provider": 1,
    "accessMode": 1
  }
]
```

只返回已启用的数据源，不返回 IP、数据库账号或密码。

`provider`：

| 值 | 数据库 |
|---:|---|
| `1` | SQL Server |
| `2` | MySQL |
| `3` | PostgreSQL |
| `4` | SQLite |
| `5` | Oracle |
| `6` | MariaDB |
| `7` | 达梦 DM8 |
| `8` | Firebird |

`accessMode`：

| 值 | 模式 |
|---:|---|
| `0` | Disabled；正常情况下不会出现在此列表 |
| `1` | ReadOnly |
| `2` | ReadWriteWithApproval |
| `3` | Development；当前仍要求写操作审批 |

AI 必须使用返回的 `id` 作为后续请求的 `dataSourceId`，不得猜测或自行构造数据源 ID。

## 5.1 按项目编号解析资源

```http
GET /api/gateway/projects/order-center
Authorization: Bearer <ACCESS_TOKEN>
```

响应包含项目的 `dataSources`、`logSources` 和 `monitorTargets` 数组。AI 应优先使用项目编号定位资源，不得把日志文件路径、Seq API Key 或监控上报密钥作为工具参数。

## 5.2 查询项目日志

```http
POST /api/gateway/logs/query
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "projectCode": "order-center",
  "logSourceKey": "order-api-log",
  "searchText": "request failed",
  "propertyName": "Application",
  "propertyValue": "Order.Api",
  "level": "Error",
  "fromUtc": "2026-08-29T00:00:00Z",
  "toUtc": "2026-08-30T00:00:00Z",
  "page": 1,
  "pageSize": 100
}
```

推荐使用 `searchText` 做不区分大小写的关键词查询，并可搭配 `propertyName`、`propertyValue` 查询结构化属性；这种写法同时适用于本机 NLog、Seq 和远程 Agent。只有熟悉 Seq 语法时才使用 `query` 传递高级 Seq Filter。`fromUtc`、`toUtc` 会在读取文件或请求 Seq 前生效，单次最长 31 天；省略时默认最近 7 天。项目关联多个启用日志源时必须填写 `logSourceKey`。响应事件包含 `timestampUtc`、`level`、`message`、`exception`、`properties`、`rawText`、`incomplete` 和 `parseWarning`。

读取日志会写入网关审计，但日志正文不会复制到内置数据库。详细配置见 [项目与日志接入说明](./项目与日志接入说明.md)。

## 5.3 查询服务器指标

```http
GET /api/gateway/projects/order-center/metrics?targetKey=order-prod-01&count=100
Authorization: Bearer <ACCESS_TOKEN>
```

返回按时间倒序排列的基础指标，并在每个采样的 `metrics` 对象中返回该节点启用的扩展指标。项目关联多个启用节点时应填写 `targetKey`；`count` 范围为 1–500。指标键名、单位和节点级选择方法见 [服务器监控使用说明](./服务器监控使用说明.md)。

## 6. 校验 SQL

```http
POST /api/gateway/sql/validate
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "sql": "SELECT id, name FROM users WHERE id = 1"
}
```

响应示例：

```json
{
  "allowed": true,
  "isReadOnly": true,
  "riskLevel": 1,
  "operation": "SELECT",
  "reasons": []
}
```

`riskLevel`：

| 值 | 风险 |
|---:|---|
| `1` | Low |
| `2` | Medium |
| `3` | High |
| `4` | Critical |

写操作校验示例：

```json
{
  "allowed": true,
  "isReadOnly": false,
  "riskLevel": 3,
  "operation": "UPDATE",
  "reasons": [
    "Write statements require local approval."
  ]
}
```

危险 SQL 示例：

```json
{
  "allowed": false,
  "isReadOnly": false,
  "riskLevel": 4,
  "operation": "DELETE",
  "reasons": [
    "Write statements require local approval.",
    "DELETE without a WHERE clause is blocked by default."
  ]
}
```

AI 应在调用查询或变更接口前先调用校验接口。如果 `allowed=false`，不得继续提交或尝试改用其他接口绕过。

## 7. 执行只读查询

```http
POST /api/gateway/query
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "dataSourceId": "11111111-1111-1111-1111-111111111111",
  "sql": "SELECT id, name FROM users WHERE status = 'active'"
}
```

响应示例：

```json
{
  "columns": ["id", "name"],
  "rows": [
    {
      "id": 1,
      "name": "Alice"
    },
    {
      "id": 2,
      "name": "Bob"
    }
  ],
  "truncated": false
}
```

注意事项：

- 此接口只允许被策略识别为只读的单条 SQL；
- 返回行数受数据源 `maxRows` 限制；
- 若 SQL 的 `FROM`、`JOIN` 或子查询引用数据源配置的表黑名单，接口直接返回 `400`，且不会连接目标数据库；
- `truncated=true` 表示结果还有更多行，AI 必须向用户明确说明结果被截断；
- 建议 SQL 显式选择必要列并使用过滤条件；
- 不要依赖 `SELECT *`；当前策略会将其标记为中风险；
- 不要在一个请求中发送多条以分号分隔的 SQL；
- 数据库异常会返回错误，AI 不应通过反复改写 SQL 尝试绕过权限或安全策略。

## 8. 提交写操作审批单

仅对数据源模式 `2` 或 `3` 使用：

```http
POST /api/gateway/changes
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "dataSourceId": "11111111-1111-1111-1111-111111111111",
  "sql": "UPDATE users SET status = 'disabled' WHERE id = 42"
}
```

成功响应：

```http
HTTP/1.1 202 Accepted
Location: /api/gateway/changes/33333333-3333-3333-3333-333333333333
```

```json
{
  "id": "33333333-3333-3333-3333-333333333333",
  "status": 1,
  "analysis": {
    "allowed": true,
    "isReadOnly": false,
    "riskLevel": 3,
    "operation": "UPDATE",
    "reasons": [
      "Write statements require local approval."
    ]
  }
}
```

`status`：

| 值 | 状态 |
|---:|---|
| `1` | Pending |
| `2` | Approved |
| `3` | Rejected |
| `4` | Executing |
| `5` | Succeeded |
| `6` | Failed |
| `7` | Expired |

收到 `202 Accepted` 后，AI 必须停止执行链并告诉用户：

- 写操作尚未执行；
- 审批单 ID；
- 需要在 AiDataGateway 桌面管理页面进行人工审核。

HTTP API 当前不提供 AI 工单状态接口；使用 MCP 的 AI 可调用只读工具 `get_change_status` 查询。无论哪种接入方式，都不得高频轮询或把 Pending 声称为已执行。

审批单默认有效期为 15 分钟，管理员可在“系统设置”中配置 1–10080 分钟。修改只影响之后新建的审批单。

## 8.1 平台 API（外部建模平台）

管理员在“平台 API”页登记外部平台连接（地址、认证方式、凭据）并导入其 Swagger 文档后，网关把每个平台接口分类为：

| `kind` | 含义 |
|---|---|
| `Read` | 建模域内的只读接口，AI 可直接调用 |
| `Write` | 建模域内的写接口，只能提交审批单；且连接必须由管理员开启“允许提交写操作” |
| `Blocked` | 建模域之外的接口（账号、SSO、用户、令牌等），AI 无法通过网关调用 |

平台查询大量使用 POST，因此分类按接口语义而不是 HTTP 方法进行；默认拒绝，只有明确识别为读的接口才归入 `Read`。

“建模域”目前包括：表、视图、页面、枚举、领域模型、词汇、操作、编码规则、建模数据（`/meta/Table`、`/meta/View`、`/meta/Page`、`/meta/Enumeration`、`/meta/DomainModel`、`/meta/Glossary`、`/meta/Action`、`/meta/CodeRule`、`/meta/Modeling`）、业务流程（`/meta/BpFlow`）、`/open-api/table`、`/oapi-doc`、`/Ai`，以及经复核单独放开的接口（如上传 API 元数据文件 `OnionApiManager-UploadApiV2`）。域内仍有两类保持 `Blocked`：运行时执行或计算类接口（流程执行与调试 `BpFlow-Execute`、公式计算、测试对象）和清缓存类接口；operationId 被多条路径共用的接口因为无法无歧义地调用，导入时也一律置为 `Blocked`。

平台 Scope 不在默认授权内，需要在“OAuth2 客户端”页为客户端显式勾选：`gateway.platform.read`（发现与读取）、`gateway.platform.change.submit`（提交写操作、查询审批单状态）。

**解析连接与接口：**

```http
GET /api/platform/connections
Authorization: Bearer <ACCESS_TOKEN>
```

```json
{
  "items": [
    {
      "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
      "key": "modeling",
      "name": "建模平台",
      "baseUrl": "http://10.0.0.1:20191",
      "authMode": "Password",
      "allowWriteSubmissions": false,
      "enabled": true,
      "uploadDirectories": "",
      "apiCounts": { "total": 716, "read": 66, "write": 110, "blocked": 540 }
    }
  ]
}
```

响应永远不包含凭据和令牌。`apiCounts.total` 为 0 表示管理员尚未导入接口目录。`uploadDirectories` 是该连接允许 AI 引用本地文件的目录（换行分隔），为空表示不允许文件上传。

```http
GET /api/platform/apis?connectionId={id}&kind=Read&keyword=Enumeration
GET /api/platform/apis/describe?connectionId={id}&operationId=Enumeration-GetAllEnumeration
```

`describe` 返回 `parameters`（路径/查询参数）、`requestBody`（`contentType` 与展开 `$ref` 后的 `schema`）和 `responses`，AI 据此构造参数。

**调用读接口：**

```http
POST /api/platform/read
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "connectionId": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
  "operationId": "Table-GetMeta",
  "pathParams": { "name": "CUS_machine_working_info" },
  "query": {},
  "body": null
}
```

`pathParams` 必须覆盖路径中的全部 `{占位符}`；`query`、`body` 只能使用接口声明的参数和结构，多余的键会被拒绝。返回：

```json
{
  "httpStatusCode": 200,
  "success": true,
  "platformCode": 0,
  "errorMessage": null,
  "body": { "code": 0, "result": { } },
  "outline": null,
  "select": null,
  "characters": 1234,
  "returnedCharacters": 1234,
  "oversized": false,
  "truncated": false,
  "durationMs": 42
}
```

`kind` 为 `Write` 或 `Blocked` 的接口调用返回 `400`。

**大响应的按需提取**：网关最多从平台读取 16 MB（超过才置 `truncated=true`），但一次交给 AI 的 JSON 不超过 256 KB。整份响应在这个范围内时 `body` 就是完整内容；超过时 `oversized=true`、`body` 为 `null`，`outline` 给出结构概要（每个成员的类型与字符数、数组长度、标量预览），据此用三个可选参数取需要的那一块：

| 参数 | 含义 |
|---|---|
| `select` | 点号路径，如 `result.components[3].props`；`[*]` 收集全部匹配为一个数组，如 `result.records[*].name`。路径不存在时报错并列出该层的成员名 |
| `from` / `count` | 对选中的数组分页：起始下标（默认 0）、元素数（默认 100，最多 500） |

选出的部分仍超过 256 KB 时再次返回 `oversized=true` 和这一部分的概要，继续收窄即可。`characters` 是平台响应的字符数，`returnedCharacters` 是本次实际返回的字符数。失败的响应（`success=false`）总是原样返回，不受 `select` 影响。

**提交平台写操作：**

```http
POST /api/platform/changes
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json

{
  "connectionId": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
  "operationId": "Enumeration-CreateEnumeration",
  "body": { "name": "Priority", "displayName": "优先级" }
}
```

```http
HTTP/1.1 202 Accepted
Location: /api/platform/changes/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb
```

```json
{
  "id": "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
  "status": "Pending",
  "method": "POST",
  "path": "/meta/Enumeration",
  "expiresAtUtc": "2026-12-28T05:30:00+00:00"
}
```

连接未开启“允许提交写操作”时返回 `400`。审批通过前请求不会离开网关；管理员在“平台 API 审批”页批准后网关才转发，执行结果通过 `GET /api/platform/changes/{id}` 读取（`status`、`responseStatusCode`、`responseBody`、`executionError`）。与 SQL 工单一样：收到 `202` 即停止执行链，不得轮询，不得声称操作已执行。

**上传文件（`multipart/form-data` 接口）：**

`describe_platform_api` 返回的 `requestBody.contentType` 为 `multipart/form-data` 的接口（如 `OnionApiManager-UploadApiV2`，分类为 Write）同样走 `POST /api/platform/changes`，只是 `body` 里的文件字段填**网关所在机器上的本地文件绝对路径**：

```json
{
  "connectionId": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
  "operationId": "OnionApiManager-UploadApiV2",
  "body": { "file": "D:\\exports\\order-api.json" }
}
```

文件字段也可写成对象 `{ "path": "D:\\exports\\order-api.json", "fileName": "order-api.zip", "contentType": "application/x-zip-compressed" }` 以指定上传时的文件名和类型；其余字段按原文作为表单字段一并发送。规则：

- 文件必须位于该连接 `uploadDirectories` 之一的目录内（管理员在“平台 API”页配置）。目录未开放、路径在目录之外、文件不存在、单次合计超过 20 MB，都会在提交时被拒绝（`400`）。
- 审批单只记录文件的绝对路径、大小和 SHA-256，不保存文件内容；审批人批准后网关才读取文件并以 multipart 发送。
- 执行时若文件已无法读取、或内容与提交时不一致（SHA-256 不同），工单标记 `Failed`，不会发送。

## 9. SQL 安全策略

| SQL 类型 | 行为 |
|---|---|
| `SELECT`、`WITH`、`EXPLAIN`、`SHOW`、`DESCRIBE`、`PRAGMA` | 可进入只读查询接口 |
| `SELECT *` | 允许，但标记为 Medium 风险提示 |
| `INSERT`、`UPDATE`、`DELETE`、`MERGE`、`REPLACE` | 只能提交审批 |
| 无 `WHERE` 的 `UPDATE`/`DELETE` | Critical，拒绝提交 |
| `CREATE TABLE` | High，只能提交审批 |
| 其他 `CREATE`、`DROP`、`TRUNCATE`、`ALTER` | Critical，拒绝 |
| `GRANT`、`REVOKE`、`EXEC`、`EXECUTE` | Critical，拒绝 |
| 多条 SQL | Critical，拒绝 |
| 未识别操作 | Critical，拒绝 |

AI 不得使用注释、编码、存储过程、数据库特有语法或其他方式规避分类结果。

## 10. 错误处理

| HTTP 状态 | 含义 | AI 应采取的动作 |
|---:|---|---|
| `400` | 参数错误、SQL 被拦截、数据源模式不允许或数据库执行错误 | 读取响应 `message`/`analysis`；不要绕过策略 |
| `401` | Token 缺失、无效或过期 | 重新获取一次 Token；仍失败则停止并报告 |
| `403` | Token 缺少 Scope | 停止调用，通知管理员检查客户端权限 |
| `404` | 数据源不存在 | 重新获取数据源列表，不要猜测 ID |
| `202` | 写操作已进入审批 | 停止自动执行，提示用户人工审批 |
| `500` | 审批后数据库执行失败等服务端问题 | 停止重试并向用户报告错误摘要 |

常见错误响应：

```json
{
  "message": "The data source does not allow write requests."
}
```

带分析结果的错误：

```json
{
  "message": "The SQL is not an approvable write statement.",
  "analysis": {
    "allowed": false,
    "isReadOnly": false,
    "riskLevel": 4,
    "operation": "DROP",
    "reasons": ["DROP is disabled by the default policy."]
  }
}
```

客户端应设置合理超时，并避免对非幂等写操作自动重试。

## 11. 推荐的 AI 工具映射

如果 AI 平台需要声明工具，可在可信适配层中映射以下四个工具。适配层负责保存 Secret、获取 Token 和发送 HTTP 请求，大模型只能看到工具参数和业务响应。

### 11.1 `gateway_list_datasources`

```json
{
  "name": "gateway_list_datasources",
  "description": "列出当前 AI 有权访问且已启用的数据源。执行任何查询前调用。",
  "inputSchema": {
    "type": "object",
    "properties": {},
    "additionalProperties": false
  }
}
```

映射：`GET /api/gateway/datasources`

### 11.2 `gateway_validate_sql`

```json
{
  "name": "gateway_validate_sql",
  "description": "在执行或提交 SQL 前分析操作类型和安全风险。",
  "inputSchema": {
    "type": "object",
    "properties": {
      "sql": {
        "type": "string",
        "description": "单条 SQL，不允许包含第二条语句。"
      }
    },
    "required": ["sql"],
    "additionalProperties": false
  }
}
```

映射：`POST /api/gateway/sql/validate`

### 11.3 `gateway_execute_query`

```json
{
  "name": "gateway_execute_query",
  "description": "在指定数据源执行已通过安全校验的只读 SQL。",
  "inputSchema": {
    "type": "object",
    "properties": {
      "dataSourceId": {
        "type": "string",
        "format": "uuid"
      },
      "sql": {
        "type": "string"
      }
    },
    "required": ["dataSourceId", "sql"],
    "additionalProperties": false
  }
}
```

映射：`POST /api/gateway/query`

### 11.4 `gateway_submit_change`

```json
{
  "name": "gateway_submit_change",
  "description": "提交单条写 SQL 供人工审批。返回 202 只表示已提单，不表示已执行。",
  "inputSchema": {
    "type": "object",
    "properties": {
      "dataSourceId": {
        "type": "string",
        "format": "uuid"
      },
      "sql": {
        "type": "string"
      }
    },
    "required": ["dataSourceId", "sql"],
    "additionalProperties": false
  }
}
```

映射：`POST /api/gateway/changes`

不要向 AI 注册以下接口：

```text
/api/setup/*
/api/auth/*
/api/admin/*
/api/approvals/*
/api/audit/*
/api/events
/connect/authorize
/connect/logout
```

## 12. 可直接提供给 AI 的操作规则

可以把以下内容作为 AI 工具说明的一部分：

```text
你通过 AiDataGateway 访问数据库。

1. 执行任何数据库操作前，先调用 gateway_list_datasources，并只使用返回的数据源 ID。
2. 生成 SQL 后先调用 gateway_validate_sql。
3. 只读 SQL 仅通过 gateway_execute_query 执行。
4. 写 SQL 仅通过 gateway_submit_change 提交人工审批；收到 Pending/202 后必须停止，不得声称操作已经执行。
5. 禁止多语句、无 WHERE 的 UPDATE/DELETE、DDL、授权语句、存储过程执行以及任何绕过安全分类的尝试。
6. 不得调用管理员接口或审批接口，不得索取、输出或保存 Client Secret。
7. 查询结果 truncated=true 时必须告诉用户结果已被截断。
8. 401 时最多重新获取一次 Token；403、策略拒绝或数据库错误时停止并向用户说明。
9. 默认只读取完成任务所需的最少列和最少数据，不使用 SELECT *，避免查询敏感字段。
```

平台 API 的对应规则：

```text
你通过 AiDataGateway 访问外部建模平台。

1. 先调用 list_platform_connections，并只使用返回的 connectionId；apiCounts.total 为 0 时提示管理员先导入接口目录。
2. 用 search_platform_apis 找接口、describe_platform_api 看参数结构，只按声明的参数传值。
3. kind=Read 的接口才能用 call_platform_read 直接调用；kind=Write 的接口只能用 submit_platform_change 提交审批，收到 Pending/202 后必须停止。
4. 返回 oversized=true 时 body 为空、outline 是结构概要：按概要用 select（点号路径，[*] 取全部）和 from/count 取需要的那一块，不要试图一次取完整的大响应；truncated=true 表示平台响应超过 16 MB，无法取得完整内容，必须告诉用户。
5. kind=Blocked 的接口不可用，不得寻找替代路径；报"does not accept write submissions"说明管理员未开启写操作，不得换连接或接口绕过。
6. 结果 success=false 或 truncated=true 时必须告诉用户；不得索取平台账号密码，凭据只由管理员在网关页面填写。
7. 文件上传类接口（requestBody.contentType 为 multipart/form-data）的 body 里，文件字段填本地绝对路径，文件必须位于连接的 uploadDirectories 之内；报 outside the upload directories 或 no upload directories 时，请用户把文件放进已开放目录或请管理员开放目录，不得改用其他路径或接口绕过。
```

## 13. 最小调用顺序

```text
获取 Token
    ↓
GET /api/gateway/datasources
    ↓
POST /api/gateway/sql/validate
    ↓
isReadOnly = true                 isReadOnly = false
    ↓                                  ↓
POST /api/gateway/query           POST /api/gateway/changes
    ↓                                  ↓
返回查询结果                       返回 Pending，等待人工审批
```

平台 API 的调用顺序：

```text
GET /api/platform/connections
    ↓
GET /api/platform/apis → GET /api/platform/apis/describe
    ↓
kind = Read                        kind = Write（连接已开启写操作）
    ↓                                  ↓
POST /api/platform/read            POST /api/platform/changes
    ↓                                  ↓
返回平台响应                        返回 Pending，等待人工审批
```

## 14. 管理端实时接口（不得注册为 AI 工具）

以下接口仅供已登录的本地管理页面使用，使用登录 Cookie 和角色授权：

| 方法 | 地址 | 用途 |
|---|---|---|
| `GET` | `/api/approvals?page=1&pageSize=20&status=Pending&keyword=table_name&dataSourceId=GUID` | 分页查询审批历史；`status`、`keyword`、`dataSourceId` 可选，按数据源过滤工单 |
| `GET` | `/api/approvals/{id}` | 查询完整 SQL、审批及执行详情 |
| `POST` | `/api/approvals/{id}/review` | 人工批准或拒绝 |
| `GET` | `/api/audit/logs?page=1&pageSize=20&keyword=select&action=query.execute&outcome=success` | 分页查询运行日志；筛选参数均可选 |
| `GET` | `/api/settings/maintenance` | 查询日志与记录清理设置 |
| `PUT` | `/api/settings/maintenance` | 更新启用状态、保留天数和每日清理时间 |
| `POST` | `/api/settings/maintenance/cleanup-now` | 立即执行一次清理 |
| `PUT` | `/api/admin/users/{id}` | 编辑用户显示名称、状态和角色 |
| `DELETE` | `/api/admin/users/{id}` | 永久删除无历史记录的非当前、非最后管理员账号 |
| `DELETE` | `/api/admin/oauth-clients/{clientId}` | 吊销客户端并删除关联授权和 Token |
| `PUT` | `/api/admin/oauth-clients/{clientId}` | 修改客户端显示名称和 Scope；撤销旧 Token，不改变 Secret |
| `GET/POST/PUT/DELETE` | `/api/admin/platform-connections` | 管理平台连接（地址、认证方式、凭据、登录语言 `language`——平台语系代码，默认 `zh_CN`，也接受 `zh-CN` 写法、写操作开关、上传目录 `uploadDirectories`——允许 AI 引用本地文件的目录白名单，每行一个绝对路径，留空则不允许上传）；`POST /{id}/test` 测试连接，`POST /{id}/import-api` 导入并分类接口目录 |
| `GET` | `/api/approvals/platform?status=Pending&keyword=&connectionId=GUID` | 分页查询平台写操作审批单 |
| `POST` | `/api/approvals/platform/{id}/review` | 人工批准（转发到平台）或拒绝 |
| `GET` | `/api/events` | 建立 SSE 长连接，接收表变更通知 |

`/api/events` 由服务端在业务数据提交后主动发送 `gateway-change` 事件。管理页面收到事件后按动作类型刷新审批、日志、数据源、用户或 OAuth2 客户端列表，不使用定时轮询。

两个分页接口统一返回 `{ items, total, page, pageSize }`。`pageSize` 范围为 1～200。
