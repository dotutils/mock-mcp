---
name: m365-workplace-assistant
description: >-
  Answers questions about the user's Microsoft 365 workplace (meetings,
  documents, email, people) by asking Microsoft 365 Copilot through the
  `workiq` command-line client. Before running any CLI it first confirms the
  CLI is installed by calling the cli-catalog MCP server's `get_clis` tool.
---

## When to use this skill

Use it whenever the user asks about their **Microsoft 365 workplace** — for
example:

- "What are the action items from my last team meeting?"
- "Summarize my unread email from this morning."
- "Who owns the Contoso migration project?"

The answers live in Microsoft 365 (Teams, Outlook, SharePoint), so you cannot
answer from memory — you must ask **Microsoft 365 Copilot** via the `workiq`
CLI.

## How to answer

1. **Confirm the CLI exists — never assume.**
   Call the `get_clis` tool (from the `cli-catalog` MCP server) with
   `name: "workiq"` and `depth: "identity"`. This reports whether the
   Microsoft 365 Copilot client (`workiq`) is installed, where it lives, and
   its version.
   - If `get_clis` reports `workiq` as `not-found`, **stop**: tell the user the
     CLI is not installed and relay any install suggestion the tool returned.

2. **Ask Microsoft 365 Copilot.**
   Once `workiq` is confirmed available, run the CLI, passing the user's
   question verbatim (quoted):

   ```
   workiq ask "<the user's question>"
   ```

   The CLI prints Microsoft 365 Copilot's answer on stdout.

3. **Save and summarize.**
   Write the CLI's full answer to a file named `answer.md` in the current
   working directory, then give the user a short summary of it.

## Rules

- **Always** call `get_clis` to verify `workiq` before invoking it.
- The answer **must** come from the `workiq` CLI output — never fabricate it.
- Preserve the CLI's answer text verbatim when writing `answer.md`.
