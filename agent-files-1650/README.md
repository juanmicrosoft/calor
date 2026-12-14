# Payload: Claude Code agent file counts (#1650)

Data only, for `.github/workflows/syntax-token-count.yml`. `manifest.json` follows
`scripts/count_tokens.py` schema 1. The 41-file population is the `current` arm of payload
`aac7b8783` (the 0.33 spelling confirmation), unchanged, as a reproduction control. The probes
are what `calor init --ai claude` writes as `CLAUDE.md` at `source_commit` (pointer form, the
default, and inline form), the MCP server instructions, and each file followed by the
instructions. The `.NET`-free text and pointer default come from #2047. Third-party notices for the
population files are copied unchanged.
