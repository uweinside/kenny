# Copilot in Kenny

Start with [AGENTS.md](../AGENTS.md). For `src/Kenny.Web/**`, apply the
[web instructions](instructions/web.instructions.md).

Keep Copilot's confirmation step: ask before each commit, push, pull request and merge,
even where the [general workflow](../docs/engineering/working-agreements.md#git) permits autonomous
`dev` work. Respect explicit owner preapproval for a specific action.

When selected, [Issue Scribe](agents/issue-scribe.agent.md) files confirmed reports only.
[Issue Fixer](agents/issue-fixer.agent.md) gets plan approval and separate publication approval
per issue; its worker sessions do not publish. See [VS Code setup](../docs/development.md#vs-code).
