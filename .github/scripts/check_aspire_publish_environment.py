"""Check the public repository's deployment configuration and review history."""

import argparse
import json
import os
import subprocess


REPOSITORY = "/repos/rkttu/LeanSteady"
ENVIRONMENT = "nuget.org"


def github(path):
    result = subprocess.run(
        [
            "gh", "api", "--method", "GET",
            "--header", "X-GitHub-Api-Version: 2026-03-10",
            REPOSITORY + path,
        ],
        check=True,
        capture_output=True,
        text=True,
    )
    return json.loads(result.stdout)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--require-approval", action="store_true")
    args = parser.parse_args()

    path = f"/environments/{ENVIRONMENT}"
    environment = github(path)
    reviewers = any(
        rule.get("type") == "required_reviewers" and rule.get("reviewers")
        for rule in environment["protection_rules"]
    )
    if not reviewers or environment.get("can_admins_bypass") is not False:
        raise SystemExit(f"Configure required reviewers and disable admin bypass for {ENVIRONMENT}.")

    policy = environment.get("deployment_branch_policy") or {}
    if policy.get("custom_branch_policies") is not True or policy.get("protected_branches") is not False:
        raise SystemExit(f"Configure selected deployment branches and tags for {ENVIRONMENT}.")

    policies = github(f"{path}/deployment-branch-policies")
    branches = [(rule.get("name"), rule.get("type")) for rule in policies["branch_policies"]]
    if policies["total_count"] != 1 or branches != [("main", "branch")]:
        raise SystemExit(f"Configure a single main branch rule for {ENVIRONMENT}.")

    if args.require_approval:
        run_id = os.environ["GITHUB_RUN_ID"]
        approvals = github(f"/actions/runs/{run_id}/approvals")
        if not isinstance(approvals, list):
            raise SystemExit(f"Unexpected approvals response for run {run_id}.")
        if not any(
            review.get("state") == "approved"
            and review.get("user", {}).get("type") == "User"
            and any(target.get("id") == environment["id"] for target in review.get("environments", []))
            for review in approvals
        ):
            raise SystemExit(f"Missing a recorded manual approval for {ENVIRONMENT} in run {run_id}.")

    print(f"Verified {ENVIRONMENT} deployment protections and selected branch main.")


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        raise SystemExit(f"GitHub did not return the required deployment configuration: {error.stderr.strip()}") from None
