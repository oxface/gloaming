# Modular monolith patterns

A preferred structure for a .NET modular monolith and the steps to build one, written as an
[agent skill](https://agentskills.io) for a consuming application's repository. It is guidance: not
a generated template, an installable package or a required Gloaming runtime.

Agents start at [`SKILL.md`](SKILL.md). It holds the workflow and says which document in
`references/` to read for which task. The documents can also be read in place.

## Install

The documents version with the Gloaming packages. Install them from the release tag of the Gloaming
version the application uses (`gloaming-v0.3.0` or later). Run from the consuming repository's root.
With the [GitHub CLI](https://cli.github.com/manual/gh_skill_install), whose `gh skill` commands are
a preview:

<!-- x-release-please-start-version -->

```sh
gh skill install oxface/gloaming modular-monolith-patterns --agent universal --scope project \
  --pin gloaming-v0.3.0
```

<!-- x-release-please-end -->

This writes `.agents/skills/modular-monolith-patterns`, which several agents share, and records the
tag in the header of the installed `SKILL.md`. Claude Code reads a folder of its own: use
`--agent claude-code`.

Without `gh skill`, use `curl`, `tar`, `find` and `sed`. For Claude Code, set `skill` to
`.claude/skills/modular-monolith-patterns`. The last command points the documents' links, which name
`main`, at the same tag:

<!-- x-release-please-start-version -->

```sh
version=0.3.0
skill=.agents/skills/modular-monolith-patterns
mkdir -p "$skill"
curl -fsSL "https://github.com/oxface/gloaming/archive/refs/tags/gloaming-v$version.tar.gz" |
  tar -xz -C "$skill" --strip-components=2 "gloaming-gloaming-v$version/modular-monolith-patterns"
find "$skill" -name '*.md' -exec sed -i.bak -e "s#\(oxface/gloaming/blob/\)main/#\1gloaming-v$version/#g" {} + &&
  find "$skill" -name '*.md.bak' -delete
```

<!-- x-release-please-end -->

Each release sets the version in both commands to its own.

The folder at `gloaming-v0.3.0` is older than these commands: it also contains the npm installer
that has since been retired, its README describes that installer, and its links point at `main`.

Commit the installed folder, and reload the agent's skill discovery when needed.

## Upgrade

1. Delete the installed folder. Installing over it keeps documents that a release removed or moved.
2. Install again with the new version.
3. Review the difference and commit it. The patterns have no changelog of their own.

Keep your own notes outside the folder, because an upgrade discards them. Do not use
`gh skill update`: it skips a pinned copy, and with `--unpin` it installs the latest release,
whatever Gloaming version the application uses, and discards local changes.

## Use

A request can be as small as:

> Apply the modular-monolith-patterns skill to this repository.
> Start with modules X (AggregateA, AggregateB) and Y (AggregateE with event sourcing).
