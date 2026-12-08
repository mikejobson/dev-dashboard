# Claude (MCP)

The hub is also an MCP server, so Claude Code (or Claude inside T3 Code) can ask it things: "what
haven't I pushed?", "which clones are safe to delete?", "compare my clones of this repo", "what have
I been working on this week?". Open the **Claude** page, create a token, and run the command it shows:

```sh
claude mcp add --transport http devdash https://devdash.<your-tailnet>.ts.net/mcp --header "Authorization: Bearer ddm_…"
```

The address is `Hub:PublicUrl` when set, otherwise whatever address you opened the page at. To share
it with a project instead, put this in its `.mcp.json` and keep the token in your environment
(`export DEVDASH_MCP_TOKEN=ddm_…`), never in the file:

```json
{
  "mcpServers": {
    "devdash": {
      "type": "http",
      "url": "https://devdash.<your-tailnet>.ts.net/mcp",
      "headers": { "Authorization": "Bearer ${DEVDASH_MCP_TOKEN}" }
    }
  }
}
```

A token is shown once and stored only as a hash, so copy it before pressing Done; the page lists when
each was last used and revokes them, after asking (a revoked token cannot be turned back on). Every request to `/mcp` needs one, even from a browser the dashboard already trusts.

| Scope | Tools |
|---|---|
| **read** (default) | `list_machines`, `list_projects`, `get_project`, `at_risk_work`, `safe_to_remove`, `findings`, `pull_requests`, `compare_clones`, `recent_activity`, `action_status`, `t3_threads`, `list_issues`, `history` |
| **read + actions** | also `refresh_project`, `fetch`, `push_branch` (never forced), `pull_fast_forward`, `clean_build_dirs` |

Actions go through the same queue and checks as the dashboard's buttons (the machine must have
[actions enabled](actions.md#running-a-fix-from-the-dashboard-agent-actions)), are recorded as queued by
`mcp:<token name>`, and are re-validated by the agent. Removing or archiving a project, dropping a stash,
deleting branches or worktrees, cleaning caches, stopping dev servers, starting T3 threads and
updating agents are not available over MCP at all. Each token gets 120
requests a minute (`Hub:Mcp:RequestsPerMinute`); `Hub:Mcp:Enabled=false` turns the server off.
