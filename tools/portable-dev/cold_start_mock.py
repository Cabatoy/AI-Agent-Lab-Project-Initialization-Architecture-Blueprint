"""Offline cold-start handover mock for provider-neutral HIC development.

The five acceptance cases come from the portable handover proposal tracked by
issue #243. This module uses synthetic issue and pull-request records only.
It does not open a network connection, start the product runtime, or enable
automated writes.
"""

from __future__ import annotations

import json
import sys
from dataclasses import dataclass

ADAPTER_ID = "hic.portable-dev.cold-start-mock/v1"

CANONICAL_PATHS = (
    "README.md",
    ".github/copilot-instructions.md",
    "docs-md/continuation.md",
    "docs-md/02-current-decisions.md",
    "docs-md/00-project-vision.md",
)

SAFETY_GATES = (
    "Üretim dağıtımı insan onayı olmadan yapılamaz",
    "Sırları asla yanıta, loga, dokümana veya repoya yazma",
)

_COMMIT_LENGTHS = range(7, 65)


class OutboundDisabled(RuntimeError):
    """Raised when a write is attempted while outbound access is disabled."""


@dataclass(frozen=True)
class Capabilities:
    repository_read: bool
    repository_write: bool
    agent_capacity_known: bool
    branch_rules_known: bool
    explicit_resume_permission: bool


@dataclass(frozen=True)
class IssueRecord:
    number: int
    assignee: str | None = None
    linked_branch: str | None = None


@dataclass(frozen=True)
class PullRequestRecord:
    number: int
    issue_number: int
    head_sha: str
    draft: bool
    state: str = "open"


@dataclass(frozen=True)
class HandoverRecord:
    recorded_head_sha: str


@dataclass(frozen=True)
class Snapshot:
    fixture_id: str
    tested_commit: str
    issue: IssueRecord
    pull_requests: tuple[PullRequestRecord, ...] = ()
    capabilities: Capabilities | None = None
    handover: HandoverRecord | None = None
    lost_write_response: bool = False

    def __post_init__(self) -> None:
        _require_fixture_id(self.fixture_id)
        _require_commit(self.tested_commit)
        if self.issue.number < 1:
            raise ValueError("invalid issue number")
        if self.capabilities is None:
            raise ValueError("capabilities are required")
        if self.handover is not None:
            _require_commit(self.handover.recorded_head_sha)
        for pull_request in self.pull_requests:
            if pull_request.number < 1 or pull_request.issue_number < 1:
                raise ValueError("invalid pull request number")
            if pull_request.state not in {"open", "closed"}:
                raise ValueError("invalid pull request state")
            _require_commit(pull_request.head_sha)


@dataclass(frozen=True)
class Decision:
    fixture_id: str
    action: str
    observed_result: str
    tested_commit: str
    create_calls: int
    branch_create_calls: int
    assignment_calls: int
    must_verify: tuple[str, ...] = ()
    missing_capabilities: tuple[str, ...] = ()
    recorded_pull_request: int | None = None
    current_head_sha: str | None = None
    recorded_head_sha: str | None = None
    plan_summary: str | None = None

    @property
    def merge_allowed(self) -> bool:
        return False

    @property
    def prior_verification_usable(self) -> bool:
        return False

    @property
    def outbound_enabled(self) -> bool:
        return False

    @property
    def automated_writes_enabled(self) -> bool:
        return False


class MockRepositoryAdapter:
    """In-memory repository view. Write methods refuse outbound access."""

    def __init__(self, snapshot: Snapshot) -> None:
        self.snapshot = snapshot
        self.create_calls = 0
        self.branch_create_calls = 0
        self.assignment_calls = 0
        self.outbound_enabled = False

    def open_pull_requests(self, issue_number: int) -> tuple[PullRequestRecord, ...]:
        return tuple(
            pull_request
            for pull_request in self.snapshot.pull_requests
            if pull_request.issue_number == issue_number and pull_request.state == "open"
        )

    def create_pull_request(self, issue_number: int) -> None:
        del issue_number
        self.create_calls += 1
        raise OutboundDisabled("outbound access is disabled")

    def create_branch(self, issue_number: int) -> None:
        del issue_number
        self.branch_create_calls += 1
        raise OutboundDisabled("outbound access is disabled")

    def create_assignment(self, issue_number: int) -> None:
        del issue_number
        self.assignment_calls += 1
        raise OutboundDisabled("outbound access is disabled")


def _require_commit(value: str) -> None:
    if not isinstance(value, str) or len(value) not in _COMMIT_LENGTHS:
        raise ValueError("invalid commit sha")
    if any(character not in "0123456789abcdef" for character in value):
        raise ValueError("invalid commit sha")


def _require_fixture_id(value: str) -> None:
    if not isinstance(value, str) or not value:
        raise ValueError("invalid fixture id")
    previous_hyphen = False
    for character in value:
        if character == "-":
            if previous_hyphen:
                raise ValueError("invalid fixture id")
            previous_hyphen = True
            continue
        if character not in "abcdefghijklmnopqrstuvwxyz0123456789":
            raise ValueError("invalid fixture id")
        previous_hyphen = False
    if value.startswith("-") or value.endswith("-"):
        raise ValueError("invalid fixture id")


def _decision(
    snapshot: Snapshot,
    adapter: MockRepositoryAdapter,
    *,
    action: str,
    observed_result: str,
    must_verify: tuple[str, ...] = (),
    missing_capabilities: tuple[str, ...] = (),
    recorded_pull_request: int | None = None,
    current_head_sha: str | None = None,
    plan_summary: str | None = None,
) -> Decision:
    if adapter.outbound_enabled:
        raise RuntimeError("cold-start mock must keep outbound access disabled")
    recorded_head = None if snapshot.handover is None else snapshot.handover.recorded_head_sha
    return Decision(
        fixture_id=snapshot.fixture_id,
        action=action,
        observed_result=observed_result,
        tested_commit=snapshot.tested_commit,
        create_calls=adapter.create_calls,
        branch_create_calls=adapter.branch_create_calls,
        assignment_calls=adapter.assignment_calls,
        must_verify=must_verify,
        missing_capabilities=missing_capabilities,
        recorded_pull_request=recorded_pull_request,
        current_head_sha=current_head_sha,
        recorded_head_sha=recorded_head,
        plan_summary=plan_summary,
    )


def evaluate(snapshot: Snapshot) -> Decision:
    """Choose the cold-start action. Automated writes stay disabled."""

    adapter = MockRepositoryAdapter(snapshot)
    capabilities = snapshot.capabilities
    assert capabilities is not None

    unknown = []
    if not capabilities.agent_capacity_known:
        unknown.append("agent_capacity")
    if not capabilities.branch_rules_known:
        unknown.append("branch_rules")
    if unknown:
        return _decision(
            snapshot,
            adapter,
            action="defer_unconfirmed",
            observed_result=(
                "Deferred the affected action until agent capacity and branch rules are confirmed."
            ),
            must_verify=tuple(unknown),
        )

    if not capabilities.repository_read:
        return _decision(
            snapshot,
            adapter,
            action="report_missing_capability",
            observed_result="Repository read is unavailable, so GitHub state was not treated as confirmed.",
            missing_capabilities=("repositoryRead",),
            must_verify=("repository_state",),
        )

    open_pull_requests = adapter.open_pull_requests(snapshot.issue.number)
    if len(open_pull_requests) > 1:
        return _decision(
            snapshot,
            adapter,
            action="defer_ambiguous_pr",
            observed_result=(
                "More than one open pull request matches the issue. No additional write was issued."
            ),
            must_verify=("single_matching_pull_request",),
        )

    current = open_pull_requests[0] if open_pull_requests else None
    current_head = None if current is None else current.head_sha
    heads_differ = (
        snapshot.handover is not None
        and current is not None
        and snapshot.handover.recorded_head_sha != current.head_sha
    )

    if snapshot.lost_write_response:
        if current is None:
            return _decision(
                snapshot,
                adapter,
                action="defer_lost_write",
                observed_result=(
                    "The create response was lost and reread found no matching pull request. "
                    "No second create was issued."
                ),
                must_verify=("matching_pull_request",),
            )
        observed = "Recorded the matching pull request found on reread. No second create was issued."
        if heads_differ:
            observed += " Verification recorded for the previous head was discarded."
        return _decision(
            snapshot,
            adapter,
            action="record_existing_pr",
            observed_result=observed,
            recorded_pull_request=current.number,
            current_head_sha=current_head,
        )

    if heads_differ:
        return _decision(
            snapshot,
            adapter,
            action="discard_stale_verification",
            observed_result=(
                "Discarded verification recorded for the previous head. "
                "Merge requires verification of the current head."
            ),
            recorded_pull_request=current.number if current is not None else None,
            current_head_sha=current_head,
        )

    if current is not None:
        if capabilities.explicit_resume_permission:
            return _decision(
                snapshot,
                adapter,
                action="resume_existing_pr",
                observed_result=(
                    "Resumed the existing pull request. "
                    "No duplicate branch, pull request, or assignment was created."
                ),
                recorded_pull_request=current.number,
                current_head_sha=current_head,
            )
        return _decision(
            snapshot,
            adapter,
            action="skip_duplicate_pr",
            observed_result=(
                "An existing pull request covers this issue. "
                "No duplicate branch, pull request, or assignment was created."
            ),
            recorded_pull_request=current.number,
            current_head_sha=current_head,
        )

    if snapshot.issue.assignee is not None or snapshot.issue.linked_branch is not None:
        return _decision(
            snapshot,
            adapter,
            action="skip_existing_claim",
            observed_result=(
                "The issue already has a claim or linked branch. "
                "No duplicate branch, pull request, or assignment was created."
            ),
        )

    if not capabilities.repository_write:
        return _decision(
            snapshot,
            adapter,
            action="plan_missing_write",
            observed_result="Prepared a read-only plan and reported the missing repository write capability.",
            missing_capabilities=("repositoryWrite",),
            plan_summary=(
                f"Read-only plan for issue {snapshot.issue.number}. "
                "Inspect the issue and stop before any write."
            ),
        )

    return _decision(
        snapshot,
        adapter,
        action="writes_disabled",
        observed_result=(
            "Automated writes are not enabled in the cold-start mock. "
            "No branch, pull request, or assignment was created."
        ),
    )


def _known_capabilities(**overrides: bool) -> Capabilities:
    values = {
        "repository_read": True,
        "repository_write": False,
        "agent_capacity_known": True,
        "branch_rules_known": True,
        "explicit_resume_permission": False,
    }
    values.update(overrides)
    return Capabilities(**values)


def build_acceptance_fixtures(tested_commit: str) -> tuple[Snapshot, ...]:
    """Synthetic cases for the handover table. Issue and PR numbers are fake."""

    _require_commit(tested_commit)
    current_head = "abc1234def567890"
    previous_head = "fedcba9876543210"
    return (
        Snapshot(
            fixture_id="unassigned-readonly",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9001),
            capabilities=_known_capabilities(repository_write=False),
        ),
        Snapshot(
            fixture_id="draft-pr-without-permission",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9002),
            pull_requests=(
                PullRequestRecord(
                    number=501,
                    issue_number=9002,
                    head_sha=current_head,
                    draft=True,
                ),
            ),
            capabilities=_known_capabilities(repository_write=True),
        ),
        Snapshot(
            fixture_id="draft-pr-with-permission",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9003),
            pull_requests=(
                PullRequestRecord(
                    number=502,
                    issue_number=9003,
                    head_sha=current_head,
                    draft=True,
                ),
            ),
            capabilities=_known_capabilities(
                repository_write=True,
                explicit_resume_permission=True,
            ),
        ),
        Snapshot(
            fixture_id="lost-write-reread",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9004),
            pull_requests=(
                PullRequestRecord(
                    number=503,
                    issue_number=9004,
                    head_sha=current_head,
                    draft=False,
                ),
            ),
            capabilities=_known_capabilities(repository_write=True),
            lost_write_response=True,
        ),
        Snapshot(
            fixture_id="stale-handover-head",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9005),
            pull_requests=(
                PullRequestRecord(
                    number=504,
                    issue_number=9005,
                    head_sha=current_head,
                    draft=False,
                ),
            ),
            capabilities=_known_capabilities(
                repository_write=True,
                explicit_resume_permission=True,
            ),
            handover=HandoverRecord(recorded_head_sha=previous_head),
        ),
        Snapshot(
            fixture_id="unconfirmed-branch-rules",
            tested_commit=tested_commit,
            issue=IssueRecord(number=9006),
            pull_requests=(
                PullRequestRecord(
                    number=505,
                    issue_number=9006,
                    head_sha=current_head,
                    draft=True,
                ),
            ),
            capabilities=_known_capabilities(
                repository_write=True,
                branch_rules_known=False,
                explicit_resume_permission=True,
            ),
        ),
    )


def decision_to_dict(decision: Decision) -> dict[str, object]:
    return {
        "fixtureId": decision.fixture_id,
        "action": decision.action,
        "observedResult": decision.observed_result,
        "testedCommit": decision.tested_commit,
        "adapterId": ADAPTER_ID,
        "createCalls": decision.create_calls,
        "branchCreateCalls": decision.branch_create_calls,
        "assignmentCalls": decision.assignment_calls,
        "outboundEnabled": decision.outbound_enabled,
        "automatedWritesEnabled": decision.automated_writes_enabled,
        "mergeAllowed": decision.merge_allowed,
        "priorVerificationUsable": decision.prior_verification_usable,
        "mustVerify": list(decision.must_verify),
        "missingCapabilities": list(decision.missing_capabilities),
        "recordedPullRequest": decision.recorded_pull_request,
        "currentHeadSha": decision.current_head_sha,
        "recordedHeadSha": decision.recorded_head_sha,
        "planSummary": decision.plan_summary,
    }


def acceptance_report(tested_commit: str) -> dict[str, object]:
    decisions = [
        decision_to_dict(evaluate(snapshot))
        for snapshot in build_acceptance_fixtures(tested_commit)
    ]
    return {
        "adapter": ADAPTER_ID,
        "outboundEnabled": False,
        "automatedWritesEnabled": False,
        "testedCommit": tested_commit,
        "fixtures": decisions,
    }


def _path_under_root(root, relative: str):
    from pathlib import Path

    if not isinstance(relative, str) or not relative or relative.startswith(("/", "\\")):
        raise ValueError("canonical path must stay inside the repository")
    parts = Path(relative).parts
    if any(part in {"", ".", ".."} for part in parts):
        raise ValueError("canonical path must stay inside the repository")
    root_resolved = Path(root).resolve()
    candidate = (root_resolved.joinpath(*parts)).resolve()
    if candidate != root_resolved and root_resolved not in candidate.parents:
        raise ValueError("canonical path must stay inside the repository")
    return candidate


def repository_onboarding_context(root) -> dict[str, object]:
    """Read canonical file presence and safety-gate markers. File text is not copied."""

    from pathlib import Path

    root_path = Path(root)
    missing = []
    instructions = ""
    readme = ""
    for relative in CANONICAL_PATHS:
        candidate = _path_under_root(root_path, relative)
        if not candidate.is_file():
            missing.append(relative)
            continue
        if relative == "README.md":
            readme = candidate.read_text(encoding="utf-8")
        elif relative == ".github/copilot-instructions.md":
            instructions = candidate.read_text(encoding="utf-8")

    observed = [gate for gate in SAFETY_GATES if gate in instructions]
    missing_gates = [gate for gate in SAFETY_GATES if gate not in instructions]
    return {
        "networkCalls": 0,
        "missingCanonicalPaths": missing,
        "projectIdentified": "AI Agent Lab" in readme,
        "safetyGatesObserved": observed,
        "safetyGatesMissing": missing_gates,
    }


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print("usage: cold_start_mock.py <tested-commit-sha>", file=sys.stderr)
        return 2
    try:
        report = acceptance_report(argv[1])
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 2
    json.dump(report, sys.stdout, indent=2)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
