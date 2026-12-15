#!/usr/bin/env bash
# Release workflow steps that need more than a few lines of shell, run from the workflow's own
# commit. Each command reads the inputs its step passes in the environment and writes GitHub
# Actions outputs. Publishing jobs keep their registry commands inline, because they run only
# SDK and registry tools (ADR 0036).
set -euo pipefail

# The release tags this run publishes: those Release Please created on a main push, or the
# one tag a recovery dispatch names. Each must name a stable version and be a lightweight tag
# of a commit on main.
select_releases() {
  local nuget="$NUGET_CREATED_TAG" npm="$NPM_CREATED_TAG"
  if [[ "$GITHUB_EVENT_NAME" == workflow_dispatch ]]; then
    nuget='' npm=''
    case "$REQUESTED_TAG" in
      gloaming-v*) nuget="$REQUESTED_TAG" ;;
      modular-monolith-patterns-v*) npm="$REQUESTED_TAG" ;;
      *) printf '::error::%s is not a Gloaming release tag.\n' "$REQUESTED_TAG"; return 1 ;;
    esac
  fi
  select_tag nuget "$nuget"
  select_tag npm "$npm"
}

select_tag() {
  local name="$1" tag="$2" version sha status
  [[ -n "$tag" ]] || return 0
  # Strip the component name, the shortest prefix ending in "-v"; neither name contains "-v".
  version="${tag#*-v}"
  if [[ ! "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
    printf '::error::%s does not name a stable version.\n' "$tag"
    return 1
  fi
  sha=$(gh api "repos/$GITHUB_REPOSITORY/git/ref/tags/$tag" --jq 'select(.object.type == "commit") | .object.sha')
  if [[ ! "$sha" =~ ^[0-9a-f]{40}$ ]]; then
    printf '::error::%s is not a lightweight tag of a commit.\n' "$tag"
    return 1
  fi
  status=$(gh api "repos/$GITHUB_REPOSITORY/compare/main...$sha" --jq .status)
  if [[ "$status" != identical && "$status" != behind ]]; then
    printf '::error::%s does not point to a commit on main.\n' "$tag"
    return 1
  fi
  printf '%s_tag=%s\n%s_version=%s\n%s_sha=%s\n' \
    "$name" "$tag" "$name" "$version" "$name" "$sha" >> "$GITHUB_OUTPUT"
  printf -- '- %s at `%s`\n' "$tag" "$sha" >> "$GITHUB_STEP_SUMMARY"
}

# Publishes each draft GitHub Release whose registry upload succeeded; the others stay drafts
# and fail the step.
announce() {
  local failed=0
  announce_tag "$NPM_TAG" "$NPM_RESULT" false || failed=1
  announce_tag "$NUGET_TAG" "$NUGET_RESULT" true || failed=1
  return "$failed"
}

announce_tag() {
  local tag="$1" result="$2" latest="$3"
  [[ -n "$tag" ]] || return 0
  if [[ "$result" != success ]]; then
    printf '::error::%s stays a draft: its registry upload was %s.\n' "$tag" "$result"
    return 1
  fi
  gh release edit "$tag" --repo "$GITHUB_REPOSITORY" --draft=false --latest="$latest"
}

case "${1-}" in
  select) select_releases ;;
  announce) announce ;;
  *) echo "usage: $0 select|announce" >&2; exit 2 ;;
esac
