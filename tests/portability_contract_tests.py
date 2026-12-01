import json
import pathlib
import re
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[1]
CONTRACT_PATH = ROOT / "contracts" / "development" / "agent-contract.v1.json"
POLICY_PATH = ROOT / "contracts" / "development" / "automation-policy.v1.yaml"


class PortabilityContractTests(unittest.TestCase):
    def test_agent_contract_has_provider_neutral_required_sections(self):
        contract = json.loads(CONTRACT_PATH.read_text(encoding="utf-8"))

        self.assertEqual(contract["$schema"], "https://json-schema.org/draft/2020-12/schema")
        self.assertEqual(contract["$defs"]["agent"]["properties"]["providerId"]["type"], "string")
        self.assertIn("credentialReference", contract["$defs"]["agent"]["required"])
        self.assertEqual(
            set(contract["$defs"]["capabilities"]["required"]),
            {
                "repositoryRead",
                "repositoryWrite",
                "fileInspection",
                "codeModification",
                "terminalExecution",
                "testExecution",
                "branchCreation",
                "commitCreation",
                "pullRequestCreation",
                "ciInspection",
                "codeReview",
                "scheduling",
                "eventAutomation",
                "backgroundExecution",
            },
        )
        self.assertEqual(
            contract["$defs"]["task"]["properties"]["claimState"]["enum"],
            [
                "unclaimed",
                "claimed",
                "blocked",
                "handover",
                "released",
                "completed",
                "cancelled",
            ],
        )

    def test_contract_contains_no_secret_shaped_values(self):
        text = CONTRACT_PATH.read_text(encoding="utf-8")
        self.assertNotRegex(text, re.compile(r"(?i)(api[_-]?key|password|token)\s*[:=]\s*['\"][^'\"]+"))
        self.assertIn("credentialReference", text)

    def test_policy_requires_claims_and_bounded_recovery(self):
        policy = POLICY_PATH.read_text(encoding="utf-8")

        required_fragments = [
            "status: contract-only",
            "active_until_owner_approval: true",
            "require_exclusive_durable_claim: true",
            "missing_or_ambiguous_claim_state: defer",
            "recoverable_failure_attempts: 3",
            "ambiguous_write: reread_before_retry",
            "duplicate_delivery: no_op",
            "durable_shared_claim_store: unverified",
        ]
        for fragment in required_fragments:
            self.assertIn(fragment, policy)

    def test_contracts_use_versioned_provider_neutral_identifiers(self):
        contract = json.loads(CONTRACT_PATH.read_text(encoding="utf-8"))
        self.assertEqual(contract["properties"]["contractVersion"]["const"], "hic.dev-agent/v1")
        self.assertNotIn("openai", contract["$id"].lower())
        self.assertNotIn("copilot", contract["$id"].lower())


if __name__ == "__main__":
    unittest.main()
