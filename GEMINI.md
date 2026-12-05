# Project Rules — WinState Migrator

## 3-Tier Agent Workflow
- **Architecture & Major Design Decisions:** Gemini 4 Carbon High (`pro` tier when using subagents)
- **Feature Implementation & UI/Engine Coding:** Gemini 4 Neon High (`inherit` / Neon session)
- **Build, Compile, Test, Release Packaging & GitHub Push:** Gemini Hydrogen High (`flash` / `flash_lite` tier when using subagents)

## GitHub Push Note
- Use `gh auth git-credential` (`git -c credential.helper="" -c credential.helper="!gh auth git-credential"`) with `GIT_TERMINAL_PROMPT=0` so background pushes never hang on Git Credential Manager.
