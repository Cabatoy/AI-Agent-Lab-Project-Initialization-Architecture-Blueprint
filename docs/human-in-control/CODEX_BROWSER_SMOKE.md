# HIC browser smoke checks with Codex

Use the repository's pinned Playwright MCP server for interactive browser checks on a disposable local HIC stack. Enable it only in a session that needs it so ordinary coding sessions carry no browser tool overhead.

1. Open a trusted checkout in Codex with Node.js, npm and a supported local browser available. Start the disposable Web UI at `http://127.0.0.1:19482` using the existing local HIC instructions.
2. From that checkout, start `codex -c mcp_servers.hic_playwright.enabled=true`. In PowerShell, use the same command. If the installed browser cannot launch, record the error and use the existing browser CI evidence.
3. When the registration UI is ready, redeem one synthetic invite, sign in, check that the expected personal workspace opens, then sign out. Use a fresh synthetic account and an isolated browser profile. Record the commit, outcome and missing coverage in the registration PR. Never attach raw invites, passwords, cookies or populated browser storage.

Keep navigation on the loopback test UI. The configured origin option is a navigation filter, so use a disposable environment for network and data isolation. Keep existing GitHub browser tests as the repeatable regression checks and use MCP for a focused smoke check or diagnosis.
