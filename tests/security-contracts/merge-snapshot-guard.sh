#!/usr/bin/env bash
set -euo pipefail

fail() { echo "::error::$*" >&2; exit 1; }

[[ "${HEAD_REPOSITORY:-}" == "${GITHUB_REPOSITORY:?}" ]] || fail 'Head repository is not the base repository.'
git check-ref-format "refs/heads/${BASE_REF:?}" || fail 'Invalid base ref.'
git check-ref-format "refs/heads/${HEAD_REF:?}" || fail 'Invalid head ref.'
base_sha="$(git ls-remote --exit-code origin "refs/heads/$BASE_REF" | cut -f1)" || fail 'Cannot resolve live base ref.'
head_sha="$(git ls-remote --exit-code origin "refs/heads/$HEAD_REF" | cut -f1)" || fail 'Cannot resolve live head ref.'
read -r checked_sha parent_base parent_head extra <<< "$(git rev-list --parents -n 1 HEAD)"
printf 'Checkout: %s\nBase parent: %s\nHead parent: %s\nLive base: %s\nLive head: %s\n' \
  "$checked_sha" "${parent_base:-}" "${parent_head:-}" "$base_sha" "$head_sha"
[[ "$checked_sha" == "${GITHUB_SHA:?}" ]] || fail 'Checkout does not match the event merge SHA.'
[[ -n "${parent_base:-}" && -n "${parent_head:-}" && -z "${extra:-}" ]] || fail 'Checkout must have exactly two parents.'
[[ "$parent_base" == "$base_sha" ]] || fail 'Merge base parent is stale.'
[[ "$parent_head" == "$head_sha" && "$parent_head" == "${EVENT_HEAD_SHA:?}" ]] || fail 'Merge head parent is stale.'
