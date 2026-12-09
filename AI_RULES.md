# AI Rules — Read Before Any Action

1. NEVER touch git — no checkout, commit, push, pull, stash, rebase, or any other git command — unless explicitly asked.
2. DISCUSS before making changes. If you're about to do something complex, explain your plan first and get approval.
3. Keep it simple. Do not over-engineer. Do not add abstraction layers that aren't needed. Follow existing patterns in the codebase.
4. If a task requires fixing multiple files, fix them one at a time, reading each file first, understanding the context, and making targeted edits.
5. When fixing nullable warnings, do not blindly add `= null!`. Understand whether the field is a value type (bool, int, etc.) or already initialized. Value types should never get `= null!`.
6. Do not add `= null!` to properties that already have initializers.
7. Do not add `= null!` to fields that are already marked nullable (e.g., `Type?`).
