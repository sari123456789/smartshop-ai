# MCP Phase 2

## SDK versions

The C# server pins `ModelContextProtocol.AspNetCore` 2.4.1, the current stable release in the official C# SDK v2 line. It includes the ASP.NET Core Streamable HTTP transport and fixes structured-content serialization issues in 2.4.0. The Python smoke client pins the official MCP SDK 2.3.0, the latest stable Python SDK v2 release inspected for this phase.

The SDK package major versions are independent package release lines; both implement the MCP wire protocol rather than matching each other by package version. Google's current ADK declares `mcp>=1.24,<3`, so Python MCP 2.3.0 is inside its published compatibility range. ADK is not installed or used in this phase. Python 3.12 is supported by the selected SDK.

## Local server

The MCP endpoint is available only in the ASP.NET Core Development environment, at `http://127.0.0.1:5187/mcp`. Streamable HTTP is configured as stateless. The four registered tools are `search_products`, `get_product_details`, `check_availability`, and `find_alternatives`. The Python smoke script always targets this loopback URL and does not permit overriding it to an external server.

Start PostgreSQL, then start the API with the following PowerShell sequence. It reads the ignored local `.env` file and builds the connection string in memory; it does not print the credential values or place them in command history. The smoke client connects to the loopback endpoint and does not call an LLM.

```powershell
docker compose up -d --wait
$local = @{}
Get-Content .env | ForEach-Object {
	if ($_ -match '^\s*([^#=]+)=(.*)$') { $local[$matches[1].Trim()] = $matches[2] }
}
$connection = [System.Data.Common.DbConnectionStringBuilder]::new()
$connection['Host'] = '127.0.0.1'
$connection['Port'] = [int]$local['POSTGRES_PORT']
$connection['Database'] = $local['POSTGRES_DB']
$connection['Username'] = $local['POSTGRES_USER']
$connection['Password'] = $local['POSTGRES_PASSWORD']
$env:SMARTSHOP_CONNECTION_STRING = $connection.ConnectionString
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project backend/SmartShop.Api --no-launch-profile
```

From PowerShell:

```powershell
& .\ai-service\.venv\Scripts\python.exe -m pip install -r .\ai-service\requirements-mcp.txt
& .\ai-service\.venv\Scripts\python.exe .\ai-service\scripts\mcp_smoke_test.py
```

## Transport and application state

Stateless Streamable HTTP creates an independent MCP server context per HTTP request; it does not persist an MCP transport session between calls. It does not create, replace, or imply a future SmartShop application chat session. No chat/session state is implemented in this phase.