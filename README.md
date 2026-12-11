# SupportDesk

SupportDesk is a local IT helpdesk portfolio project built with C#, ASP.NET Core Web API, Entity Framework Core, SQL Server, and SignalR. Employees submit and track their own requests. Support agents can search the full queue, assign tickets, and review suggestions before changing the ticket category or priority.

Employees can attach up to three files per ticket. PNG and JPEG screenshots can be up to 2 MB, and UTF-8 `.log` or `.txt` files can be up to 256 KB. SupportDesk re-encodes images to remove embedded metadata and stores attachments in SQL Server. Ticket owners and agents can open them. The conversation shows public replies to both parties and agent-only notes to agents.

## Run on Windows in VS Code

1. Open this folder in VS Code. The project requires the .NET 10 SDK and a SQL Server instance. Its default connection targets the local `SQLEXPRESS` instance with Windows authentication.
2. Press **Ctrl+Shift+B** and choose **Run SupportDesk** if prompted. From the integrated PowerShell terminal, the equivalent is:

   ```powershell
   dotnet run --artifacts-path "$env:TEMP/SupportDeskPortfolio-artifacts"
   ```

3. Open [http://127.0.0.1:5129](http://127.0.0.1:5129). First startup creates the `SupportDeskPortfolio` SQL Server database and inserts sample accounts and tickets. The Windows account needs permission to create this database. Stop the app with **Ctrl+C** in the task terminal.

To use a different SQL Server instance, set the connection string for your terminal before running the app. Use a new database reserved for this project:

```powershell
$env:ConnectionStrings__SqlServer='Server=(localdb)\MSSQLLocalDB;Database=SupportDeskPortfolio;Integrated Security=True;TrustServerCertificate=True'
```

### Demo accounts

Click **Employee** or **Support agent** on the sign-in screen. To test account isolation, use `employee2@supportdesk.local` in a separate browser profile or private window. The second agent is `agent2@supportdesk.local`. All sample accounts use the password `SupportDesk!123`. The app binds to `127.0.0.1` for the local demo.

### Run with Docker Compose

From this directory, set an `MSSQL_SA_PASSWORD` environment variable with a SQL Server-compatible strong password and run `docker compose up --build`. SQL Server runs in a Linux amd64 container and keeps data in a named volume. The app publishes to `127.0.0.1:5129`. Set `SUPPORTDESK_PORT=5130` before running Compose if the Windows demo already occupies port 5129. Compose uses demo accounts and keeps the SQL port inside the container network.

### Environment settings and account management

| Setting | Purpose |
| --- | --- |
| `ASPNETCORE_URLS` | Set Kestrel's addresses. Without it the app uses `http://127.0.0.1:5129` or the configured `Port`. |
| `AllowedHosts` | Set the accepted host names for a deployment, separated by semicolons. Defaults to localhost and 127.0.0.1. |
| `ConnectionStrings__SqlServer` | Set the SQL Server connection string. |
| `Demo__Enabled` | Enable seeded demo logins. Defaults to off when a URL is explicitly configured. |
| `Cookies__RequireHttps` | Defaults to on with demo disabled. Use HTTPS for shared deployments. |
| `Proxy__KnownAddress` | Trust forwarded protocol and client IP from this specific reverse proxy address. |
| `Docs__Enabled` | Enable `/swagger` and `/openapi/v1.json`. Defaults to on in demo mode. |
| `Accounts__AllowRegistration` | Allow self-service employee registration. Defaults to on in demo mode. |
| `Admin__Email`, `Admin__Password` | Bootstrap the first administrator, with a password of at least 12 characters. |

In Compose, set `SUPPORTDESK_ADMIN_EMAIL` and `SUPPORTDESK_ADMIN_PASSWORD` to initialize the administrator. In **Account management**, admins can provision employees and agents, change their roles, deactivate or reactivate accounts, revoke sessions, and issue single-use reset codes valid for 30 minutes. Changing an account's role or status revokes its existing sessions. Deactivation or demotion also releases the agent's unresolved assignments. Users enter their reset code through **Use a reset code** on the sign-in screen. Leave demo disabled in a shared deployment and supply HTTPS through Kestrel or a trusted proxy.

Five incorrect sign-in attempts lock that account for 15 minutes. A successful password reset clears the lock. The existing IP rate limit still applies to sign-in requests.

### Database migrations

Startup runs EF Core migrations. The upgrade recognizes the original SupportDesk tables and records the baseline before applying the new schema. Existing tickets and attachments remain in place. To scaffold future migrations, run `dotnet tool restore` and `dotnet ef migrations add MigrationName` from this directory. [EF Core migrations documentation](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/managing)

### Enable OpenAI triage

The default `Demo` mode uses local keyword rules and displays **Demo suggestion** in the dashboard. OpenAI mode sends ticket titles and descriptions to the configured provider. Use synthetic tickets for portfolio demonstrations.

The AI suggests a category, priority and short summary in the support agent's ticket view. It leaves the ticket's actual fields alone until an agent saves a decision. Screenshots are available to the person resolving the ticket and are excluded from the AI request.

Agents can use **Draft reply** to generate an editable response from the ticket and its latest public replies. The draft stays in the reply box until an agent posts it. OpenAI requests omit internal notes and redact common secret patterns in the input. The **Similar resolved tickets** panel searches titles and categories and shows the last public reply before resolution when one is available.

Demo mode recognizes common exception patterns in attached text logs locally. For OpenAI analysis, explicitly enable `Triage__IncludeLogExcerpts=true` to send up to 4,096 characters of redacted `.log` or `.txt` excerpts as part of triage. Review logs for sensitive data before attaching them. Log analysis can suggest a clue from a stack trace for agents to check.

From the project folder, store the key in .NET user secrets for development. These PowerShell commands read it without echoing or adding it to command history:

```powershell
$supportDeskKey = Read-Host 'OpenAI API key' -AsSecureString
dotnet user-secrets set 'Triage:ApiKey' ([System.Net.NetworkCredential]::new('', $supportDeskKey).Password)
Remove-Variable supportDeskKey
$env:ASPNETCORE_ENVIRONMENT='Development'
$env:Triage__Mode='OpenAI'
dotnet run --artifacts-path "$env:TEMP/SupportDeskPortfolio-artifacts"
```

`Triage:Model` and `Triage:Endpoint` can be overridden through user secrets or environment variables. `Triage:MaxCompletionTokens` defaults to 1200 and can be raised for a reasoning model. Set `Triage__Mode` to `Manual` to stop the triage worker from polling. The provider call has a 12-second timeout. A timeout, refusal, truncated response, or invalid response moves the ticket to **Manual review**. Agents can continue working and retry triage when a provider is enabled. [OpenAI Chat Completions reference](https://developers.openai.com/api/reference/resources/chat)

## Interview demonstration

1. Sign in as an employee, submit **VPN disconnects during client calls**, and attach a PNG or JPEG of a synthetic error message. Try the description **The VPN disconnects and the team is blocked company-wide.**
2. Sign in as a support agent in a second browser profile or private window. Open the ticket and click the screenshot to inspect it. The demo suggests **Network** and **Urgent**. Click **Use suggestion** to copy the proposed fields, choose the actual priority, assign the ticket, set it to **In progress**, and save.
3. Watch the employee’s ticket update in the first window without refreshing. Resolve it as the agent and show the activity log. Sign in as the second employee to demonstrate that the first employee’s ticket is outside their account.
4. Explain how the background worker reads pending rows from SQL Server and how a revision token protects simultaneous edits. Keep one app instance running for the local demo.

Post a public reply and an agent-only note while both sessions are open. The first public agent reply completes the first-response SLA. The queue highlights approaching or missed deadlines and lets agents view their assignments, unassigned tickets, or tickets needing manual review. **Queue metrics** shows average recorded resolution time, counts by category, and the percentage of reviewed suggestions accepted by an agent.

| Priority | First response | Resolution |
| --- | --- | --- |
| Urgent | 1 hour | 4 hours |
| High | 4 hours | 12 hours |
| Normal | 24 hours | 72 hours |
| Low | 48 hours | 120 hours |

## API and data flow

| Request | Operation | Access |
| --- | --- | --- |
| `POST /api/session` | Sign in with email and password | Demo accounts |
| `GET`, `DELETE /api/session` | Read or end the current session | Signed in |
| `GET /api/tickets` | List and filter by `q`, `status`, `priority`, `queue`, `sort`, `page`, and `pageSize`. Search `#12` for an exact ID or `500` for a matching ID or error text. | Employees see their own, agents see all |
| `GET /api/tickets/counts` | Count visible tickets by status | Signed in |
| `GET /api/session/antiforgery` | Get a form token for multipart uploads | Signed in |
| `POST /api/tickets` | Create a JSON ticket or upload multipart `title`, `description`, and optional `evidence` files with `X-CSRF-Token` | Signed in |
| `GET /api/tickets/{id}` | Read ticket, conversation, SLA deadlines, and activity | Owner or agent |
| `POST /api/tickets/{id}/comments` | Post a public reply or an agent-only note | Owner or agent, notes are agent-only |
| `POST /api/tickets/{id}/ai-draft` | Generate an unsent draft from the ticket and public conversation with `X-CSRF-Token` | Agent |
| `GET /api/tickets/{id}/similar` | Find similar resolved tickets and their last public replies before resolution | Agent |
| `GET /api/tickets/{id}/evidence/{evidenceId}` | Open a private attachment. Add `?download=true` to save it. | Owner or agent |
| `PUT /api/tickets/{id}` | Update `status`, `category`, `priority`, and `assigneeId` with the current `revision` | Agent |
| `GET /api/tickets/agents` | List valid assignees | Agent |
| `GET /api/tickets/metrics` | Read resolution, category, and suggestion-review metrics | Agent |
| `POST /api/tickets/{id}/triage/retry` | Retry manual review with the current `revision` | Agent |
| `/hubs/tickets` | Receive the `TicketChanged` SignalR event | Owner and agents |

The `Tickets` table stores the agent’s decisions separately from proposed category, priority, and summary. The background worker updates the persisted triage state, then SignalR sends the ticket ID to authorised clients. The dashboard fetches the latest data through the API. A stale save returns HTTP `409`, and a ticket outside an employee’s scope returns HTTP `404`. [Microsoft EF Core SQL Server provider](https://learn.microsoft.com/en-us/ef/core/providers/sql-server/) · [Microsoft SignalR JavaScript client](https://learn.microsoft.com/en-us/aspnet/core/signalr/javascript-client?view=aspnetcore-10.0)

## Run the verification suite

Run the xUnit suite with `dotnet test SupportDesk.Tests/SupportDesk.Tests.csproj`. It uses a real SQLite database in memory and local HTTP fixtures for AI responses. To use SQL Server instead, set `SUPPORTDESK_TEST_SQLSERVER` to a test server connection string before running the same command. The suite creates and removes its own isolated databases. GitHub Actions runs both database variants and checks the Docker Compose app's health. The Node suite below runs further SQL Server and bounded local load checks.

Use Node.js 22.2 or newer. Start a second instance that uses a separate SQL Server database because the tests write synthetic tickets. In one PowerShell terminal:

```powershell
$env:Port='5134'
$env:Triage__Mode='Demo'
$env:ConnectionStrings__SqlServer='Server=.\SQLEXPRESS;Database=SupportDeskEvidenceVerification;Integrated Security=True;TrustServerCertificate=True'
dotnet run --artifacts-path "$env:TEMP/SupportDeskEvidence-test"
```

In another terminal from the project folder:

```powershell
node --test tests/supportdesk.test.mjs
```

The suite checks text-only tickets, screenshot storage and access, metadata removal, invalid-file rejection without partial saves, agent overrides, and stale edits. It runs 240 mixed requests at 20-way concurrency with a local p95 target of 2 seconds, then sends a 24-request screenshot burst. Uploads use a two-request concurrency limit and a four-request queue. Over-capacity requests return HTTP `429` so users can retry. Measurements describe the machine and workload tested. [Microsoft rate-limiting documentation](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0)
