# AiDataGateway MCP Server 接入说明

## 1. 地址与传输

AiDataGateway 内置无状态 MCP Streamable HTTP Server：

```text
http://127.0.0.1:5127/mcp
```

服务器兼容 MCP `2025-06-18`、`2025-03-26` 和 `2024-11-05`，初始化时优先协商客户端请求的受支持版本。当前没有需要服务端主动通知的能力，因此只使用 HTTP `POST /mcp`；`GET` 和 `DELETE` 返回 `405`，不提供旧版 `/sse` 端点。

## 2. OAuth2 鉴权

MCP 只接受 OAuth2 Bearer Token，不接受管理页面 Cookie。先使用初始化时保存或后台新建的 Client ID、Client Secret 获取 Token：

```http
POST http://127.0.0.1:5127/connect/token
Content-Type: application/x-www-form-urlencoded

grant_type=client_credentials&
client_id=<CLIENT_ID>&
client_secret=<CLIENT_SECRET>&
scope=gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read
```

之后每个 MCP 请求携带：

```http
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json
Accept: application/json, text/event-stream
```

支持 OAuth Client Credentials 扩展的 MCP 客户端可以配置：

- MCP URL：`http://127.0.0.1:5127/mcp`
- Token URL：`http://127.0.0.1:5127/connect/token`
- Client ID、Client Secret：后台生成的凭据
- Scope：`gateway.datasource.read gateway.query.execute gateway.change.submit gateway.logs.read gateway.metrics.read`

不支持自动换 Token 的客户端，应由可信的本地启动器或凭据组件获取和刷新 Token。不要把 Client Secret 写入 Prompt 或发给大模型。

授权发现地址：

```text
http://127.0.0.1:5127/.well-known/oauth-authorization-server
http://127.0.0.1:5127/.well-known/oauth-protected-resource
```

## 3. MCP 工具

| 工具 | Scope | 行为 |
|---|---|---|
| `list_data_sources` | `gateway.datasource.read` | 返回已启用数据源及其 ID、类型、访问模式、行数上限和表黑名单 |
| `list_projects` | `gateway.datasource.read` | 返回已启用项目及其关联数据源、日志源、监控节点标识 |
| `list_log_sources` | `gateway.logs.read` | 列出全部或指定项目的已启用日志源，不返回路径、配置或密钥 |
| `query_logs` | `gateway.logs.read` | 查询本地 NLog 或 Seq 结构化事件；旧客户端可兼容使用 `gateway.query.execute` |
| `query_server_metrics` | `gateway.metrics.read` | 查询项目关联的本机或远端服务器 CPU、内存、磁盘、网络和运行时间 |
| `validate_sql` | 已认证 | 只分析 SQL，不连接数据库 |
| `query_database` | `gateway.query.execute` | 执行只读 SQL，强制应用 SQL 策略、表黑名单和最大返回行数 |
| `submit_change` | `gateway.change.submit` | 仅生成待人工审批工单，不批准、不直接执行 SQL |
| `get_change_status` | `gateway.change.submit` | 查询指定工单的 Pending、Rejected、Succeeded、Failed 或 Expired 状态 |
| `list_platform_connections` | `gateway.platform.read` | 返回已启用的平台连接及其读/写/屏蔽接口数、是否允许写操作；不含凭据 |
| `search_platform_apis` | `gateway.platform.read` | 按关键字与分类（Read/Write/Blocked）检索已导入的平台接口目录 |
| `describe_platform_api` | `gateway.platform.read` | 返回平台接口的声明参数及展开后的请求/响应结构 |
| `call_platform_read` | `gateway.platform.read` | 执行分类为 Read 的平台接口；Write 与 Blocked 接口一律拒绝。超过 256 KB 的响应返回 `oversized=true` 与结构概要 `outline`，用 `select`（点号路径）/`from`/`count` 分块提取 |
| `submit_platform_change` | `gateway.platform.change.submit` | 把平台 Write 接口提交为审批单，不批准、不直接发送；连接须由管理员开启写操作。文件上传类接口的文件字段填本地绝对路径，文件须位于连接开放的“上传目录”内，批准后网关才读取并发送 |
| `get_platform_change_status` | `gateway.platform.change.submit` | 查询平台审批单状态及执行后的平台响应 |

MCP 没有审批工具。`submit_change` / `submit_platform_change` 返回 Pending 后，必须由 Administrator 或 Approver 在桌面管理页面审核；平台写操作在批准前不会离开网关。平台 Scope 不在默认授权内，需管理员在“OAuth2 客户端”页为客户端显式勾选。

## 3.1 查询项目日志

先调用 `list_projects` 获取项目编号及 `logSourceKey`。项目只有一个启用日志源时可省略 `logSourceKey`；有多个时必须明确指定：

```json
{
  "jsonrpc": "2.0",
  "id": 20,
  "method": "tools/call",
  "params": {
    "name": "query_logs",
    "arguments": {
      "projectCode": "order-center",
      "logSourceKey": "order-api-seq",
      "query": "@Level = 'Error'",
      "count": 100
    }
  }
}
```

对于 Seq，`query` 使用 Seq Filter 表达式；对于本地 NLog，`query` 是不区分大小写的全文/属性搜索。返回包含结构化属性、异常、原始记录和不完整记录提示。详见 [项目与日志接入说明](./项目与日志接入说明.md)。

## 3.2 查询服务器指标

先把监控节点关联到项目，然后调用：

```json
{
  "jsonrpc": "2.0",
  "id": 21,
  "method": "tools/call",
  "params": {
    "name": "query_server_metrics",
    "arguments": {
      "projectCode": "order-center",
      "targetKey": "order-prod-01",
      "count": 100
    }
  }
}
```

项目只有一个启用监控节点时可省略 `targetKey`。部署远端 Agent 见 [服务器监控使用说明](./服务器监控使用说明.md)。

## 4. 初始化示例

```http
POST /mcp HTTP/1.1
Host: 127.0.0.1:5127
Authorization: Bearer <ACCESS_TOKEN>
Content-Type: application/json
Accept: application/json, text/event-stream
MCP-Protocol-Version: 2025-06-18
Mcp-Method: initialize

{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "initialize",
  "params": {
    "protocolVersion": "2025-06-18",
    "capabilities": {},
    "clientInfo": {
      "name": "local-ai-client",
      "version": "1.0.0"
    }
  }
}
```

初始化完成后客户端可发送 `notifications/initialized`。通知没有 `id`，服务器返回 HTTP `202`。

## 5. 获取工具列表

```json
{
  "jsonrpc": "2.0",
  "id": 2,
  "method": "tools/list",
  "params": {}
}
```

## 6. 只读查询

先调用 `list_data_sources` 获取真实 `dataSourceId`，再调用：

```json
{
  "jsonrpc": "2.0",
  "id": 3,
  "method": "tools/call",
  "params": {
    "name": "query_database",
    "arguments": {
      "dataSourceId": "11111111-1111-1111-1111-111111111111",
      "sql": "SELECT id, name FROM users WHERE id = 1"
    }
  }
}
```

成功结果同时提供文本 `content` 和机器可读的 `structuredContent`。如果 SQL 不是只读、引用黑名单表或违反安全策略，工具结果的 `isError` 为 `true`，且不会连接目标数据库。

## 7. 提交写操作审批

```json
{
  "jsonrpc": "2.0",
  "id": 4,
  "method": "tools/call",
  "params": {
    "name": "submit_change",
    "arguments": {
      "dataSourceId": "11111111-1111-1111-1111-111111111111",
      "sql": "UPDATE users SET display_name = 'Alice' WHERE id = 1"
    }
  }
}
```

返回的 `structuredContent` 包含 `id`、`status`、`analysis` 和 `expiresAtUtc`。`status=Pending` 只表示工单已创建，不代表 SQL 已执行。

审批有效期由管理员在“系统设置”中配置，默认 15 分钟，范围 1–10080 分钟。设置只影响新建工单。

## 8. 查询工单状态

```json
{
  "jsonrpc": "2.0",
  "id": 5,
  "method": "tools/call",
  "params": {
    "name": "get_change_status",
    "arguments": {
      "changeId": "22222222-2222-2222-2222-222222222222"
    }
  }
}
```

状态含义：

| 状态 | 含义 |
|---|---|
| `Pending` | 等待人工审批 |
| `Rejected` | 人工拒绝，未执行 |
| `Succeeded` | 已批准且执行成功 |
| `Failed` | 已批准但数据库执行失败 |
| `Expired` | 超过工单有效期，不能再批准 |

状态查询应由用户动作或合理退避机制触发，不要高频轮询。

## 9. 安全边界

1. MCP 只能使用 Bearer Token；管理页面 Cookie 不能调用。
2. MCP 不暴露审批、用户、OAuth 客户端、设置和数据源管理接口。
3. AI 只能提交写操作建议，批准和执行权仍由本地用户掌握。
4. REST 与 MCP 共用同一 SQL/日志服务、数据源权限、表黑名单、行数限制和审计日志。
5. `Mcp-Method`、`Mcp-Name` 请求头如存在，必须与 JSON-RPC 请求体一致，避免代理层与应用层理解不同。
6. 平台接口只能来自管理员导入的接口目录，AI 不能指定任意 URL；路径与查询参数必须与接口声明一致。分类默认拒绝，建模域之外（账号、SSO、用户、令牌等）的接口永远不可调用；域内的运行时执行类接口（流程执行/调试、公式计算）与 operationId 被多条路径共用的接口同样不可调用；写接口还要通过连接上的写操作开关和人工审批两道闸。
