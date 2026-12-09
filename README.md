# SupportDesk

SupportDesk is a local IT helpdesk portfolio project built with C#, ASP.NET Core Web API, Entity Framework Core, SQL Server, and SignalR. Employees submit and track their own requests. Support agents can search the full queue, assign tickets, and review suggestions before changing the ticket category or priority.

Employees can attach up to three PNG or JPEG screenshots per ticket, 2 MB each. SupportDesk validates and re-encodes them, then stores the image bytes and metadata in SQL Server. Ticket details list the files, and only the ticket owner or a support agent can open them. Startup adds the evidence table to an existing SupportDesk database and retains existing tickets.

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

### Enable OpenAI triage

The default `Demo` mode uses local keyword rules and displays **Demo suggestion** in the dashboard. OpenAI mode sends ticket titles and descriptions to the configured provider. Use synthetic tickets for portfolio demonstrations.

The AI suggests a category, priority and short summary in the support agent's ticket view. It leaves the ticket's actual fields alone until an agent saves a decision. Screenshots are available to the person resolving the ticket and are excluded from the AI request.

From the project folder, store the key in .NET user secrets for development. These PowerShell commands read it without echoing or adding it to command history:

```powershell
$supportDeskKey = Read-Host 'OpenAI API key' -AsSecureString
dotnet user-secrets set 'Triage:ApiKey' ([System.Net.NetworkCredential]::new('', $supportDeskKey).Password)
Remove-Variable supportDeskKey
$env:ASPNETCORE_ENVIRONMENT='Development'
$env:Triage__Mode='OpenAI'
dotnet run --artifacts-path "$env:TEMP/SupportDeskPortfolio-artifacts"
```

`Triage:Model` and `Triage:Endpoint` can be overridden through user secrets or environment variables. Set `Triage__Mode` to `Manual` to skip suggestions entirely. The provider call has a 12-second timeout. A timeout, refused request, or invalid response moves the ticket to **Manual review**. Agents can continue working and retry triage when a provider is enabled. [OpenAI Chat Completions reference](https://developers.openai.com/api/reference/resources/chat)

## Interview demonstration

1. Sign in as an employee, submit **VPN disconnects during client calls**, and attach a PNG or JPEG of a synthetic error message. Try the description **The VPN disconnects and the team is blocked company-wide.**
2. Sign in as a support agent in a second browser profile or private window. Open the ticket and click the screenshot to inspect it. The demo suggests **Network** and **Urgent**. Click **Use suggestion** to copy the proposed fields, choose the actual priority, assign the ticket, set it to **In progress**, and save.
3. Watch the employee’s ticket update in the first window without refreshing. Resolve it as the agent and show the activity log. Sign in as the second employee to demonstrate that the first employee’s ticket is outside their account.
4. Explain how the background worker reads pending rows from SQL Server and how a revision token protects simultaneous edits. Keep one app instance running for the local demo.

## API and data flow

| Request | Operation | Access |
| --- | --- | --- |
| `POST /api/session` | Sign in with email and password | Demo accounts |
| `GET`, `DELETE /api/session` | Read or end the current session | Signed in |
| `GET /api/tickets` | List and filter by `q`, `status`, `priority`, `page`, and `pageSize` | Employees see their own, agents see all |
| `GET /api/tickets/counts` | Count visible tickets by status | Signed in |
| `GET /api/session/antiforgery` | Get a form token for multipart uploads | Signed in |
| `POST /api/tickets` | Create a JSON ticket or upload multipart `title`, `description`, and optional `evidence` files with `X-CSRF-Token` | Signed in |
| `GET /api/tickets/{id}` | Read ticket and activity | Owner or agent |
| `GET /api/tickets/{id}/evidence/{evidenceId}` | Open a private screenshot. Add `?download=true` to save it. | Owner or agent |
| `PUT /api/tickets/{id}` | Update `status`, `category`, `priority`, and `assigneeId` with the current `revision` | Agent |
| `GET /api/tickets/agents` | List valid assignees | Agent |
| `POST /api/tickets/{id}/triage/retry` | Retry manual review with the current `revision` | Agent |
| `/hubs/tickets` | Receive the `TicketChanged` SignalR event | Owner and agents |

The `Tickets` table stores the agent’s decisions separately from proposed category, priority, and summary. The background worker updates the persisted triage state, then SignalR sends the ticket ID to authorised clients. The dashboard fetches the latest data through the API. A stale save returns HTTP `409`, and a ticket outside an employee’s scope returns HTTP `404`. [Microsoft EF Core SQL Server provider](https://learn.microsoft.com/en-us/ef/core/providers/sql-server/) · [Microsoft SignalR JavaScript client](https://learn.microsoft.com/en-us/aspnet/core/signalr/javascript-client?view=aspnetcore-10.0)

## Run the verification suite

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
