---
layout: default
title: hook
parent: CLI Reference
nav_order: 9
permalink: /cli/hook/
---

# calor hook

Internal commands for Claude Code hook integration. These commands are called automatically by Claude Code hooks and are not typically invoked directly.

```bash
calor hook <subcommand> [args]
```

---

## Overview

The `hook` command provides subcommands that integrate with Claude Code's hook system to enforce Calor-first development. When you run `calor init --ai claude`, it configures these hooks automatically.

---

## Subcommands

### validate-write

Validates Write tool calls to enforce Calor-first development.

```bash
calor hook validate-write <tool-input-json>
```

**Behavior:**

| File Type | Action |
|:----------|:-------|
| `.calr` files | Allowed (exit 0) |
| `.g.cs` generated files | Allowed (exit 0) |
| Files in `obj/` directory | Allowed (exit 0) |
| `.cs` files with a directory segment spelled exactly `tests` (for example `tests/MathTests.cs`) | Allowed (exit 0) |
| Other `.cs` files, including `tests.cs`, `contests/Foo.cs`, `tests-old/Foo.cs` and `Tests/Foo.cs` | **Blocked** (exit 1) |

**Example:**

```bash
# This will be blocked (exit 1)
calor hook validate-write '{"file_path": "MyClass.cs"}'

# Output:
# BLOCKED: Cannot create C# file 'MyClass.cs'
#
# This is an Calor-first project. Create an .calr file instead:
#   MyClass.calr
#
# C# test files are allowed under tests/ (for example tests/MathTests.cs).
#
# For syntax, use the calor_help tool of the calor MCP server, or the Calor section of your agent file (CLAUDE.md, AGENTS.md or GEMINI.md).

# This will be allowed (exit 0)
calor hook validate-write '{"file_path": "MyClass.calr"}'

# C# test files are allowed too (exit 0)
calor hook validate-write '{"file_path": "tests/MathTests.cs"}'
```

`validate-edit` and `codex-write --phase pre` apply the same rule, so an agent can
create and edit C# test files under `tests/`.

---

## How Hooks Work

When you initialize a project with `calor init --ai claude`, it creates `.claude/settings.json` with hook configuration:

```json
{
  "hooks": {
    "PreToolUse": [
      {
        "matcher": "Write",
        "hooks": [
          {
            "type": "command",
            "command": "calor hook validate-write $TOOL_INPUT"
          }
        ]
      }
    ]
  }
}
```

This hook runs **before** every Write tool call. If the hook returns exit code 1, Claude Code blocks the operation and shows the error message to Claude, who will then retry with an `.calr` file.

---

## User Experience

When Claude tries to create a `.cs` file in an Calor-initialized project:

1. Claude calls the Write tool with a `.cs` file path
2. The hook intercepts the call and validates the path
3. Hook returns exit 1 with guidance message
4. Claude Code blocks the write operation
5. Claude sees the error and creates an `.calr` file instead

This enforcement happens automatically - no user intervention required.

---

## Troubleshooting

### Hook Not Blocking .cs Files

1. **Verify hooks are configured:**
   ```bash
   cat .claude/settings.json
   ```
   Should contain `PreToolUse` hook for `Write`

2. **Verify calor is in PATH:**
   ```bash
   which calor
   calor hook validate-write '{"file_path": "test.cs"}'
   echo $?  # Should be 1
   ```

3. **Restart Claude Code** - hooks are loaded at session start

### Re-enable Hooks After Manual Removal

```bash
calor init --ai claude --force
```

---

## See Also

- [calor init](/calor/cli/init/) - Initialize Calor with hook configuration
- [Claude Integration](/calor/getting-started/claude-integration/) - Using Calor with Claude
