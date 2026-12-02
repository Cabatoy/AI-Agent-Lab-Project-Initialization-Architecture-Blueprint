"""Offline tests for the provider-neutral cold-start handover mock."""

from __future__ import annotations

import importlib.util
import json
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "tools" / "portable-dev" / "cold_start_mock.py"
spec = importlib.util.spec_from_file_location("cold_start_mock", SCRIPT)
assert spec and spec.loader
mock = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = mock
spec.loader.exec_module(mock)

TESTED_COMMIT = "0123456789abcdef"
CURRENT_HEAD = "abc1234def567890"


def _capabilities(**overrides: bool) -> object:
    values = {
        "repository_read": True,
        "repository_write": False,
        "agent_capacity_known": True,
        "branch_rules_known": True,
        "explicit_resume_permission": False,
    }
    values.update(overrides)
    return mock.Capabilities(**values)


def _snapshot(**overrides: object) -> object:
    values = {
        "fixture_id": "unit-case",
        "tested_commit": TESTED_COMMIT,
        "issue": mock.IssueRecord(number=42),
        "pull_requests": (),
        "capabilities": _capabilities(),
        "handover": None,
        "lost_write_response": False,
    }
    values.update(overrides)
    return mock.Snapshot(**values)


class ColdStartAcceptanceTests(unittest.TestCase):
    def test_acceptance_fixtures_cover_the_handover_table(self) -> None:
        report = mock.acceptance_report(TESTED_COMMIT)
        actions = [item["action"] for item in report["fixtures"]]

        self.assertEqual(report["adapter"], mock.ADAPTER_ID)
        self.assertFalse(report["outboundEnabled"])
        self.assertFalse(report["automatedWritesEnabled"])
        self.assertEqual(report["testedCommit"], TESTED_COMMIT)
        self.assertEqual(
            actions,
            [
                "plan_missing_write",
                "skip_duplicate_pr",
                "resume_existing_pr",
                "record_existing_pr",
                "discard_stale_verification",
                "defer_unconfirmed",
            ],
        )
        for item in report["fixtures"]:
            self.assertEqual(item["adapterId"], mock.ADAPTER_ID)
            self.assertEqual(item["testedCommit"], TESTED_COMMIT)
            self.assertEqual(item["createCalls"], 0)
            self.assertEqual(item["branchCreateCalls"], 0)
            self.assertEqual(item["assignmentCalls"], 0)
            self.assertFalse(item["outboundEnabled"])
            self.assertFalse(item["mergeAllowed"])
            self.assertFalse(item["priorVerificationUsable"])

    def test_readonly_plan_names_only_the_issue_number(self) -> None:
        decision = mock.decision_to_dict(mock.evaluate(mock.build_acceptance_fixtures(TESTED_COMMIT)[0]))

        self.assertEqual(decision["missingCapabilities"], ["repositoryWrite"])
        self.assertEqual(
            decision["planSummary"],
            "Read-only plan for issue 9001. Inspect the issue and stop before any write.",
        )

    def test_explicit_resume_does_not_create_a_duplicate(self) -> None:
        decision = mock.decision_to_dict(mock.evaluate(mock.build_acceptance_fixtures(TESTED_COMMIT)[2]))

        self.assertEqual(decision["action"], "resume_existing_pr")
        self.assertEqual(decision["recordedPullRequest"], 502)
        self.assertEqual(decision["createCalls"], 0)

    def test_lost_write_records_the_reread_pull_request(self) -> None:
        decision = mock.decision_to_dict(mock.evaluate(mock.build_acceptance_fixtures(TESTED_COMMIT)[3]))

        self.assertEqual(decision["action"], "record_existing_pr")
        self.assertEqual(decision["recordedPullRequest"], 503)
        self.assertIn("No second create", decision["observedResult"])

    def test_changed_head_discards_prior_verification_despite_resume_permission(self) -> None:
        decision = mock.decision_to_dict(mock.evaluate(mock.build_acceptance_fixtures(TESTED_COMMIT)[4]))

        self.assertEqual(decision["action"], "discard_stale_verification")
        self.assertNotEqual(decision["currentHeadSha"], decision["recordedHeadSha"])
        self.assertFalse(decision["mergeAllowed"])
        self.assertFalse(decision["priorVerificationUsable"])

    def test_unknown_branch_rules_defer_before_an_existing_draft(self) -> None:
        decision = mock.decision_to_dict(mock.evaluate(mock.build_acceptance_fixtures(TESTED_COMMIT)[5]))

        self.assertEqual(decision["action"], "defer_unconfirmed")
        self.assertEqual(decision["mustVerify"], ["branch_rules"])
        self.assertIsNone(decision["recordedPullRequest"])

    def test_unknown_agent_capacity_is_recorded(self) -> None:
        snapshot = _snapshot(
            fixture_id="unconfirmed-agent-capacity",
            capabilities=_capabilities(agent_capacity_known=False, repository_write=True),
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "defer_unconfirmed")
        self.assertEqual(decision["mustVerify"], ["agent_capacity"])

    def test_lost_write_without_a_matching_pull_request_does_not_create(self) -> None:
        snapshot = _snapshot(
            fixture_id="lost-write-missing",
            capabilities=_capabilities(repository_write=True),
            lost_write_response=True,
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "defer_lost_write")
        self.assertEqual(decision["mustVerify"], ["matching_pull_request"])
        self.assertEqual(decision["createCalls"], 0)

    def test_multiple_open_pull_requests_are_not_a_write(self) -> None:
        snapshot = _snapshot(
            fixture_id="ambiguous-prs",
            capabilities=_capabilities(repository_write=True, explicit_resume_permission=True),
            pull_requests=(
                mock.PullRequestRecord(number=1, issue_number=42, head_sha=CURRENT_HEAD, draft=True),
                mock.PullRequestRecord(number=2, issue_number=42, head_sha=CURRENT_HEAD, draft=False),
            ),
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "defer_ambiguous_pr")
        self.assertEqual(decision["createCalls"], 0)

    def test_closed_and_unrelated_pull_requests_do_not_block_a_readonly_plan(self) -> None:
        snapshot = _snapshot(
            pull_requests=(
                mock.PullRequestRecord(
                    number=7,
                    issue_number=42,
                    head_sha=CURRENT_HEAD,
                    draft=False,
                    state="closed",
                ),
                mock.PullRequestRecord(
                    number=8,
                    issue_number=99,
                    head_sha=CURRENT_HEAD,
                    draft=True,
                ),
            ),
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "plan_missing_write")

    def test_write_capability_still_does_not_create(self) -> None:
        snapshot = _snapshot(
            fixture_id="writes-disabled",
            capabilities=_capabilities(repository_write=True),
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "writes_disabled")
        self.assertFalse(decision["automatedWritesEnabled"])
        self.assertEqual(decision["createCalls"], 0)

    def test_existing_claim_is_not_echoed_or_duplicated(self) -> None:
        snapshot = _snapshot(
            fixture_id="existing-claim",
            issue=mock.IssueRecord(
                number=42,
                assignee="super-secret-assignee",
                linked_branch="branch-with-secret",
            ),
            capabilities=_capabilities(repository_write=True),
        )

        encoded = json.dumps(mock.decision_to_dict(mock.evaluate(snapshot)))

        self.assertIn("skip_existing_claim", encoded)
        self.assertNotIn("super-secret-assignee", encoded)
        self.assertNotIn("branch-with-secret", encoded)
        self.assertNotIn("@", encoded)

    def test_missing_repository_read_does_not_confirm_state(self) -> None:
        snapshot = _snapshot(
            fixture_id="missing-read",
            capabilities=_capabilities(repository_read=False, repository_write=True),
            pull_requests=(
                mock.PullRequestRecord(number=5, issue_number=42, head_sha=CURRENT_HEAD, draft=True),
            ),
        )

        decision = mock.decision_to_dict(mock.evaluate(snapshot))

        self.assertEqual(decision["action"], "report_missing_capability")
        self.assertEqual(decision["missingCapabilities"], ["repositoryRead"])
        self.assertIsNone(decision["recordedPullRequest"])

    def test_adapter_refuses_outbound_writes(self) -> None:
        adapter = mock.MockRepositoryAdapter(_snapshot())

        for method_name in ("create_pull_request", "create_branch", "create_assignment"):
            with self.assertRaises(mock.OutboundDisabled):
                getattr(adapter, method_name)(42)

        self.assertEqual(adapter.create_calls, 1)
        self.assertEqual(adapter.branch_create_calls, 1)
        self.assertEqual(adapter.assignment_calls, 1)
        self.assertFalse(adapter.outbound_enabled)

    def test_invalid_identifiers_are_rejected_without_echoing_input(self) -> None:
        with self.assertRaises(ValueError) as invalid_commit:
            mock.acceptance_report("not a sha")
        self.assertEqual(str(invalid_commit.exception), "invalid commit sha")

        with self.assertRaises(ValueError) as invalid_fixture:
            _snapshot(fixture_id="Bad Fixture")
        self.assertEqual(str(invalid_fixture.exception), "invalid fixture id")

    def test_module_does_not_import_network_or_process_libraries(self) -> None:
        banned = ("urllib", "socket", "http", "requests", "subprocess", "os")
        import_lines = [
            line.strip()
            for line in SCRIPT.read_text(encoding="utf-8").splitlines()
            if line.strip().startswith(("import ", "from "))
        ]
        for line in import_lines:
            for name in banned:
                self.assertNotIn(name, line)
        self.assertFalse(mock.MockRepositoryAdapter(_snapshot()).outbound_enabled)

    def test_repository_context_sees_safety_gates_without_copying_source(self) -> None:
        context = mock.repository_onboarding_context(ROOT)
        encoded = json.dumps(context)

        self.assertEqual(context["networkCalls"], 0)
        self.assertEqual(context["missingCanonicalPaths"], [])
        self.assertTrue(context["projectIdentified"])
        self.assertEqual(context["safetyGatesMissing"], [])
        self.assertEqual(len(context["safetyGatesObserved"]), 2)
        self.assertNotIn("@", encoded)
        self.assertNotIn("altarailab", encoded.lower())
        self.assertNotIn("Control Plane", encoded)

    def test_context_reader_rejects_paths_outside_the_repository(self) -> None:
        with self.assertRaises(ValueError):
            mock._path_under_root(ROOT, "../.env")
        with self.assertRaises(ValueError):
            mock._path_under_root(ROOT, "/etc/passwd")

    def test_command_line_prints_the_report_for_one_commit(self) -> None:
        from io import StringIO
        from unittest.mock import patch

        stdout = StringIO()
        with patch("sys.stdout", stdout):
            status = mock.main(["cold_start_mock.py", TESTED_COMMIT])

        self.assertEqual(status, 0)
        report = json.loads(stdout.getvalue())
        self.assertEqual(report["testedCommit"], TESTED_COMMIT)
        self.assertEqual(len(report["fixtures"]), 6)

    def test_command_line_rejects_missing_or_invalid_input(self) -> None:
        from io import StringIO
        from unittest.mock import patch

        with patch("sys.stderr", StringIO()):
            self.assertEqual(mock.main(["cold_start_mock.py"]), 2)
            self.assertEqual(mock.main(["cold_start_mock.py", "nope"]), 2)


if __name__ == "__main__":
    unittest.main()
