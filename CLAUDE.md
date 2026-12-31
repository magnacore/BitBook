@AGENTS.md

## GitFlow (the owner's rule, also in AGENTS.md → Git workflow)

Always follow GitFlow:

- `main` holds released code only; every release is tagged `vX.Y.Z`.
- `develop` is the integration branch (and the default branch on GitHub until the first release).
- Every change is made on `feature/<todo-id>-<slug>`, branched from `develop`, and merged back into `develop` with `--no-ff`, after `./build.sh` is green. Never commit directly to `main` or `develop`.
- Releases are prepared on `release/X.Y.Z` (from `develop`) and merged into both `main` and `develop`. Urgent fixes go on `hotfix/X.Y.Z` (from `main`), merged into both.
- Push to `origin` (github.com/magnacore/BitBook) only when the owner asks: `main`, `develop` and tags. Unfinished feature branches may be pushed so GitHub's Windows and Mac machines can test them (owner, 2026-12-31).
