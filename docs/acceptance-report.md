# Acceptance Report

This report maps each test case of the specification (TC-01 to TC-53) to the evidence in this repository. It is for the
product owner and SPMS. It says which test cases automated tests cover, which the demo covers, which are covered only in
part, and which DAAMS (Lake Admin) must test on its side.

## How to read this report

Each test case has one class:

| Class | Meaning |
|---|---|
| Covered (automated) | A unit test or an integration test checks the expected result and the acceptance criterion. |
| Covered (demo) | `dev/federated/demo.sh` shows the test case end to end. Automated tests cover parts of it. |
| Partly covered | Tests cover part of the test case. The notes say what is missing, or where the code does something else. |
| Not covered | No test and no demo step checks it. |
| Evolution | The specification puts it out of the scope of this delivery. |
| Lake Admin/DAAMS side | DAAMS tests it on its side. The notes give the evidence for the orchestrator's part, when there is one. |

The evidence names a test as `Class.Method`. The test projects are:

| Project | What it tests | Needs |
|---|---|---|
| `Submission/Submission.Api.Tests` | The orchestrator (Submission API): intake, permits, signing, studies, keys, audit | Nothing |
| `Agent/Agent.Api.Tests` | The node (Agent) and the aggregator | Docker and the runner image for the Docker tests, the `crypt4gh` CLI for the cipher tests (both skip without them) |
| `Egress/Data-Egress-API.Tests` | The hospital's review app (Egress) | Nothing |
| `runner/tests` | The runner image: the researcher's code, datasets, results, code scan, notebook conversion | `runner/test.sh` |
| `deploy/single-server/tests` | The single-server deployment: compose file, realms, Caddy, secrets | Python 3 |
| `Tests/Federated.IntegrationTests` | The real loop on the dev stack: orchestrator, Agent, Egress app, aggregator | The dev stack, the `crypt4gh` CLI in the test container |

The specification's numbering has gaps. The final revision of the specification does not contain TC-04, TC-05, TC-07,
TC-10, TC-17, TC-20, TC-23, TC-24, TC-26, TC-28, TC-29, TC-30 and TC-35. This report does not cover them. No test case
in the final revision is marked as evolution.

## Summary

| Class | Count | Test cases |
|---|---|---|
| Covered (automated) | 27 | TC-01, 03, 06, 08, 09, 12, 13, 14, 15, 16, 18, 19, 21, 25, 27, 33, 36, 38, 39, 41, 42, 43, 44, 45, 46, 47, 48 |
| Covered (demo) | 1 | TC-11 |
| Partly covered | 7 | TC-02, 22, 31, 32, 34, 37, 40 |
| Not covered | 0 | |
| Evolution | 0 | |
| Lake Admin/DAAMS side | 5 | TC-49, 50, 51, 52, 53 |
| **Total** | **40** | |

The demo also shows TC-15, TC-19 and TC-39, which automated tests cover.

## Test cases

| ID | Title | Class | Evidence | Notes |
|---|---|---|---|---|
| TC-01 | Connection with a key and a token | Covered (automated) | `NodeKeyTests.A_hospital_logs_in_with_its_key_and_not_with_a_secret` (integration). `ClientAssertionTests` (Agent). `test_realms.py: test_nodes_log_in_with_their_own_key_from_the_registry` (deploy). | The integration test gets a token with the node's key, calls the orchestrator, and finds a `CLIENT_LOGIN` event for the node's client. It does not check the event's authentication method. The deploy test checks that each node client uses `client-jwt`. The Orchestrator realm sets no token lifespan, so Keycloak's default of 5 minutes applies. No test checks the lifespan. |
| TC-02 | Connection refused | Partly covered | `NodeKeyTests.A_hospital_logs_in_with_its_key_and_not_with_a_secret` and `.A_key_past_its_expiry_date_no_longer_logs_in` (integration). `FederatedTaskControllerTests.A_release_signature_is_checked` (unknown, removed and expired keys, with the `release_refused` audit entry). `AggregationTests.A_release_with_a_bad_signature_is_refused_and_a_compromised_key_fails_the_study` (integration). | Missing: no test calls the orchestrator with an expired access token and expects 401. The API validates the token lifetime (`Program.cs`), but no test proves it. The integration test finds a `CLIENT_LOGIN_ERROR` event with an error, but does not check that it names the `kid`. |
| TC-03 | Crypt4GH encryption of the node's result | Covered (automated) | `Crypt4ghCipherTests` (Agent: round trip, another key does not decrypt). `DoFederatedAggregationWorkTests.A_result_that_cannot_be_read_fails_the_version`. `AggregationTests.A_result_encrypted_to_another_key_fails_the_study` and `OutputGateTests.Approved_result_is_released_and_stored_with_the_reviewed_sha256` (integration). `FederatedTaskControllerTests.A_release_signature_is_checked` (`other_ciphertext`). | A changed byte is refused at two points. At the release, the hospital's signature covers the ciphertext hash, so the orchestrator refuses it with `invalid_signature`. At the aggregator, a file it cannot decrypt fails the study version with `result_unreadable`. |
| TC-06 | Key rotation | Covered (automated) | `FederatedKeysTests.A_key_expires_after_its_validity_and_is_flagged_before`, `.The_sweep_removes_expired_keys_and_names_those_about_to_expire`, `.A_removed_key_leaves_the_jwks_but_stays_in_the_list`. `FederatedAggregationTests.GetPending_gives_each_result_its_signature_and_key` (results signed before a rotation or an expiry stay valid). `NodeKeyTests.A_key_past_its_expiry_date_no_longer_logs_in` (integration). | Default validity is one year. A key is flagged `expiring` 30 days before. The sweep removes an expired key as `expired`. The orchestrator logs a warning once a day for each expiring key (`FederatedStudySweep.SweepKeysAsync`). No test checks the daily warning. |
| TC-08 | Federated permit | Covered (automated) | `TesRoutesTests.A_study_its_permit_does_not_cover_is_refused`, `.A_permit_ending_before_the_usual_deadline_ends_the_version`, `.A_permit_ending_later_or_never_keeps_the_usual_deadline`. `DaamsPermitsTests.Reads_the_hospitals_a_federated_permit_covers`, `.Reads_the_end_date_of_an_active_permit`. `InputGateTests.Intake_refuses_a_permit_DAAMS_does_not_allow` and `StudyTests.A_study_ends_with_its_permit` (integration). | A study outside the permit is refused with `permit_mismatch`, and nothing is stored or sent. The study deadline is never later than the permit's end. The hospitals' task signatures expire with it. |
| TC-09 | Submission without an active permit | Covered (automated) | `FederatedTaskControllerTests.Enqueue_refuses_a_permit_DAAMS_does_not_allow`. `TesRoutesTests.CreateTask_refuses_a_revoked_permit`, `.A_permit_whose_end_has_passed_is_refused_as_expired`. `InputGateTests.Intake_refuses_a_permit_DAAMS_does_not_allow` (integration). | Codes: `permit_expired`, `permit_revoked`, `permit_not_started`, `permit_missing`. The tests check that no version, no task and no dispatch exist. |
| TC-11 | Refusal by the node's reviewer | Covered (demo) | `demo.sh` main path: hospital-c's reviewer rejects, A and B are pooled, the audit shows C's rejection. `OutputGateTests.Reviewer_rejection_is_reported_with_the_reason_and_nothing_is_stored` and `StudyTests.Rejected_review_ends_the_study_incomplete` (integration). `FederatedStudyAuditTests.The_audit_says_whether_each_hospital_contributed`. `DoFederatedTaskWorkTests.A_rejected_result_is_deleted_after_its_report`. | The integration stack has two hospitals, so the "three nodes, one rejects" case runs only in the demo. The pooled document gives the number of hospitals (`sites`). The study's audit and the TES metadata name each hospital, its phase and the reason. |
| TC-12 | Node without response | Covered (automated) | `FederatedStudySweepTests.Sweep_cancels_open_parts_at_the_deadline`, `.A_deadline_before_the_permits_end_gives_the_usual_outcomes`. `FederatedStudyVersionTests.Decide_follows_the_minimum_and_the_deadline`. `FederatedStudyAuditTests.The_audit_says_whether_each_hospital_contributed` (`timed_out`). | Unit tests only. The dev stack's deadline is 30 minutes, so the integration tests do not wait for it. With 2 or more released results at the deadline, the version is pooled (reason `timeout`). The silent hospital shows as not contributed, `timed_out`. |
| TC-13 | Insufficient contributions | Covered (automated) | `FederatedStudyVersionTests.Decide_follows_the_minimum_and_the_deadline`. `FederatedStudySweepTests.Sweep_decides_undecided_versions_and_leaves_the_rest`. `StudyTests.Rejected_review_ends_the_study_incomplete` and `AggregationTests.One_hospital_study_releases_its_result_on_its_own` (integration). | Outcome `incomplete`, with `minimum_unreachable` or `timeout_below_minimum` and a message, on the TES task that DAAMS reads. A study that names one hospital ends with that hospital's result. |
| TC-14 | Signature checked at the node | Covered (automated) | `TaskSignatureTests.An_unsigned_or_altered_task_is_refused`. `DoFederatedTaskWorkTests.Unsigned_or_altered_task_is_refused_before_any_data`, `.A_result_is_not_released_for_a_task_whose_signature_fails`. | The node reports `invalid_signature` at its input checks. The test uses a dataset reader that fails on use, so the refusal comes before any data access. |
| TC-15 | Count and mean | Covered (automated) | `AggregationTests.Two_hospitals_are_pooled` and `TesApiTests.Daams_submits_follows_and_fetches_its_single_hospital_result` (integration). `demo.sh` main path (three hospitals: counts and rates). | The integration test pools a count and a mean from two hospitals. The hospital's own result is crypt4gh bytes. DAAMS gets the pooled result but 403 on a hospital's result. The review in Lake Admin and the release to the researcher are on the DAAMS side. |
| TC-16 | Researcher's code | Covered (automated) | `test_notebook.py` (runner: conversion, the same notebook gives the same bytes). `test_check.py: test_passes_with_dry_run` (prints `code_sha256`). `DoFederatedTaskWorkTests.Code_whose_hash_no_longer_matches_is_refused_without_reading_data`, `.Execute_unapproved_image_is_rejected_by_input_checks`. `AggregationTests.Two_hospitals_are_pooled` (integration). | The conversion and the check run in the researcher's SPE. Their submission through Lake Admin is on the DAAMS side. |
| TC-18 | Review of the result at the node | Covered (automated) | `DoFederatedTaskWorkTests.Waiting_task_without_decision_reports_nothing`, `.Waiting_approved_task_is_released_with_the_reviewed_sha`. `OutputGateTests` (integration: approve, reject, result changed after registration). `FederatedEgressTests.CompleteEgress_federated_sends_reviewer_time_reason_and_sha`, `.CompleteEgress_federated_rejection_without_reason_is_refused_and_nothing_is_sent`. | A rejection needs a reason. An approval takes an optional comment (`EgressOutputApprovalTests.Approval_keeps_its_optional_comment`). The specification asks for a decision "with grounds". The code does not require grounds for an approval. |
| TC-19 | Minimum cell after aggregation | Covered (automated) | `AcroPoolingTests.Pools_and_withholds`. `AggregationTests.Acro_tables_are_pooled_and_small_cells_withheld`, `.A_pooled_n_below_the_minimum_fails_the_study` (integration). `DoFederatedAggregationWorkTests.Refuses_before_staging_anything` (`small`). `demo.sh` main path. | A cell below 10 is withheld, with secondary suppression. A pooled n below 10 fails the study with `small_numbers`. Each node's value reaches the orchestrator only as crypt4gh bytes. |
| TC-21 | Result type not allowed | Covered (automated) | `test_result.py: test_invalid_return`, `test_not_a_dict_message` (runner). `CodeExecutionTests.Malformed_InvalidResult`, `.Exited_NoFile_RunFailed`. `DoFederatedTaskWorkTests.Error_task_reports_without_file_and_saves_nothing`. | `site_analysis` must return a JSON-serialisable dict. Anything else is `invalid_result`. The Agent reads only `/outputs/result.json`. An error report carries no file. |
| TC-22 | Aggregation record | Partly covered | `DoFederatedAggregationWorkTests.Pools_the_acro_tables_into_the_document` (pooled again: the same result). `FederatedStudyAuditTests.GetStudyAudit_shows_each_results_signature_and_key`, `.GetStudyAudit_of_an_aggregated_version_shows_how_it_was_produced`. `AggregationTests.Two_hospitals_are_pooled` (integration). | Missing: no test has a hospital compare its own ciphertext hash and signature with the audit. The re-pool test uses two results, not three. |
| TC-25 | No linkage | Covered (automated) | `TesRoutesTests.A_stored_result_names_its_notes_for_DAAMS`. `DoFederatedAggregationWorkTests.Pools_the_acro_tables_into_the_document`. | A result pooled from several hospitals carries the note `duplicates_possible`. No route resolves duplicates between nodes, so the operation is not available by design. |
| TC-27 | Cancellation by revocation | Covered (automated) | `FederatedHaltTests.A_permit_revoked_halt_stops_the_study`. `TesApiTests.Each_stop_says_who_stopped_the_study` and `CancelTests` (integration). `DoFederatedTaskWorkTests.Canceling_task_with_pending_review_is_withdrawn_deleted_and_reported_canceled`, `.A_cancel_records_the_result_deletion`. | Lake Admin halts with `type: permit_revoked`. Each node withdraws the review, deletes the unreleased result and reports its clean-up. |
| TC-31 | Dataset in the node's bucket | Partly covered | `DatasetUploadPolicyTests`, `DatasetReaderTests` (Agent). `StudyTests.Each_hospital_runs_on_its_own_dataset` (integration). `test_compose.py: test_hospital_services_join_only_their_own_network` (deploy). | The upload policy, the per-hospital dataset and the separate networks are tested. Missing: no test checks that accesses to the bucket are audited. The release carries the dataset hash, and the clean-up report records the copy, but RustFS access logs are not checked. |
| TC-32 | Access from outside the node | Partly covered | `test_compose.py: test_hospital_services_join_only_their_own_network` (deploy). `TesRoutesTests.A_study_its_permit_does_not_cover_is_refused` (`permit_mismatch`). | The study outside the permit is refused. Missing: no test tries to read hospital A's bucket from the orchestrator, the aggregator or hospital B. The deployment puts each hospital's services on its own network, which the test checks. |
| TC-33 | Only the aggregator reads a result | Covered (automated) | `AggregationTests.Two_hospitals_are_pooled` and `OutputGateTests.Approved_result_is_released_and_stored_with_the_reviewed_sha256` (integration). `test_compose.py: test_results_are_encrypted_to_the_aggregator_and_only_it_holds_the_private_key` (deploy). | The stored result starts with the crypt4gh magic and does not parse as JSON. Only the aggregator mounts the private key. |
| TC-34 | Clean-up at the end of the study | Partly covered | `DoFederatedTaskWorkTests.A_released_result_is_kept_and_the_earlier_record_survives_a_restart`, `.A_rejected_result_is_deleted_after_its_report`, `.A_cancel_records_the_result_deletion`. `CodeExecutionTests.Removing_a_run_records_its_dataset_copy`. `FederatedStudyAuditTests.GetStudyAudit_shows_each_hospitals_cleanup`. `FederatedReviewRetentionTests` (Egress, 30 days). `AggregationTests.Two_hospitals_are_pooled` (integration). | The code differs from the expected result. The node deletes the dataset copy, but it keeps a released result as the hospital's record of what left (`result`, `kept`). A rejected or cancelled result is deleted. Each item is recorded with its hash and time. |
| TC-36 | Hash mismatch | Covered (automated) | `DoFederatedAggregationWorkTests.A_result_that_cannot_be_read_fails_the_version` (`hash differs`), `.A_signature_that_does_not_hold_fails_the_version`. `FederatedAggregationTests.GetPending_fails_a_version_whose_site_file_cannot_be_read_back`. `FederatedTaskControllerTests.GetTaskResult_tampered_object_500_and_serves_nothing`. | The version fails with `result_unreadable` or `invalid_signature`. Nothing runs and nothing is pooled. |
| TC-37 | ACRO evidence | Partly covered | `AcroPoolingTests.Pools_and_withholds`, `.Refuses_evidence_that_does_not_match`. `DoFederatedAggregationWorkTests.Every_report_carries_each_hospitals_figures`, `.Pooling_problems_fail_the_study`. `FederatedAggregationTests.ReportAggregation_stores_each_hospitals_figures`. `FederatedResultDocumentTests.Validate_checks_the_acro_evidence`. `test_acro_evidence.py` (runner). | The evidence is checked and pooled, and its hash is stored at the orchestrator. The code differs for the mixed case. When one hospital sends ACRO tables and the other sends none, pooling refuses the evidence and the study fails with `invalid_result`. The specification expects the node without ACRO to follow the normal control. |
| TC-38 | Task changed after signing | Covered (automated) | `TaskSignatureTests.An_unsigned_or_altered_task_is_refused` (task ID, study, dataset, image, code hash, resources, permit, researcher, hospitals). `DoFederatedTaskWorkTests.Code_whose_hash_no_longer_matches_is_refused_without_reading_data`, `.Unsigned_or_altered_task_is_refused_before_any_data`. | `invalid_signature` or `code_hash_mismatch`, reported before any data access. |
| TC-39 | Code with a network connection | Covered (automated) | `InputGateTests.Unsafe_code_is_refused_before_the_dataset_is_read` (integration). `DoFederatedTaskWorkTests.Poll_UnsafeCode_RejectedWithRules`. `DockerCodeRunnerTests.NetworkCall_Fails`. `test_scan.py` (runner). `demo.sh` R1. | The code scan refuses `import-not-allowed` with `unsafe_code`. If the code got past the scan, the run container still has no network. |
| TC-40 | Verification by a third party | Partly covered | `FederatedTaskControllerTests.A_release_signature_is_checked`. `DoFederatedAggregationWorkTests.A_signature_that_does_not_hold_fails_the_version`. `docs/federated-tasks.md`, "Verifying a result without the orchestrator". | The signature check over the ciphertext hash is tested, and a changed ciphertext fails. Missing: no test or tool does the documented third-party procedure. The signature itself comes from the orchestrator's API (`GetTask`, `GetStudyAudit`). |
| TC-41 | Permit ends during the study | Covered (automated) | `FederatedStudySweepTests.A_version_open_at_its_permits_end_is_canceled_and_not_pooled`, `.A_version_all_final_only_after_its_permits_end_is_canceled`, `.A_version_still_waiting_to_be_pooled_at_its_permits_end_is_canceled`. `FederatedAggregationTests.Nothing_is_pooled_after_the_permit_ended`. `FederatedTaskControllerTests.Report_complete_after_the_deadline_is_refused_and_stores_no_file`. | Outcome `canceled`, `permit_ended`. A late release is refused with `task_canceling`. |
| TC-42 | A code failure does not expose data | Covered (automated) | `test_researcher.py: test_exception_text_never_reaches_result`, `test_keyerror_on_a_value` (runner). `CodeExecutionTests.RunnerError_UsesFixedMessage`. `DockerCodeRunnerTests.ForgedErrorMessage_NeverReported`. `DoFederatedTaskWorkTests.Internal_error_does_not_leak_exception_text`. `AggregationTests.Aggregate_that_raises_fails_the_study` (integration, `error_line`). | A node reports a code and a fixed sentence. The aggregation reports `code_error` and the line of `aggregate()`, nothing of the exception. |
| TC-43 | Review decision from another account | Covered (automated) | `FederatedEgressDecisionTests.Decision_from_an_account_other_than_the_egress_app_is_forbidden`, `.Federated_review_from_tre_admin_is_forbidden`. | 403. No decision is recorded and nothing acts on it. |
| TC-44 | Read by the auditor | Covered (automated) | `TesRoutesTests.An_auditor_sees_every_study_and_never_stops_one_as_the_orchestrator`. `FederatedStudyAuditTests.Study_reads_need_these_roles`, `.GetStudyAudit_of_an_aggregated_version_shows_how_it_was_produced`, `.GetStudyAudit_shows_each_results_signature_and_key`. | `orchestrator-auditor` reads studies and audits, not `GetTaskResult` or `GetStudyResult`. The audit shows ciphertext hashes only, never a plaintext hash. Role checks only, no integration test logs in as the auditor. |
| TC-45 | Study with one node | Covered (automated) | `AggregationTests.One_hospital_study_releases_its_result_on_its_own` (integration). `DoFederatedAggregationWorkTests.Passes_a_single_hospitals_result_through_without_running_code`, `.Runs_the_code_unless_one_hospital_has_no_aggregate`. `FederatedTaskControllerTests.Enqueue_one_hospital_is_accepted_with_or_without_aggregate`. | Without `aggregate()`, the result is released on its own, after the same small-number checks. If the code defines `aggregate()`, the aggregator runs it on the one result. |
| TC-46 | Input checks refuse a study | Covered (automated) | `DoFederatedTaskWorkTests.Execute_unapproved_image_is_rejected_by_input_checks`, `.Execute_missing_dataset_reports_rejected_by_input_checks`. `FederatedInputChecksTests`. `InputGateTests.Hospital_input_checks_stop_a_task_for_a_dataset_the_hospital_does_not_hold` (integration). `FederatedStudyAuditTests.The_audit_says_whether_each_hospital_contributed`. | The part ends `rejected_by_input_checks`. The other parts go on (`FederatedStudyVersionTests.Decide_follows_the_minimum_and_the_deadline`). On the dev stack an unapproved image cannot reach a node, so only unit tests cover it. |
| TC-47 | Version history | Covered (automated) | `TesRoutesTests.List_by_permit_gives_each_study_and_version_newest_first`. `TesApiTests.Versions_are_listed_by_permit_and_study` (integration). `FederatedStudyAuditTests.GetStudyAudit_of_an_aggregated_version_shows_how_it_was_produced`. `FederatedStudyVersionTests.Version_task_carries_its_hospitals_and_no_result`. | Each version shows its code hash, its hospitals and the pooled hash. The HDAB reviewer sees the history in Lake Admin, from the TES listing. That view is on the DAAMS side. |
| TC-48 | Dataset hash in the release | Covered (automated) | `test_dataset.py: test_sha256_is_of_the_csv_bytes` (runner). `CodeExecutionTests.Ok_UsesHashFromRunLabel_AfterDatasetReuploaded`, `.Ok_HashMismatch_InvalidResult`. `FederatedResultDocumentTests.Validate_rejects_bad_datasetSha256`. | The release statement signs `dataset_sha256`. A replaced extract gives another hash. The opposition filter belongs to the hospital's own data preparation, before the extract reaches the bucket. |
| TC-49 | Federated study request with one dataset per node | Lake Admin/DAAMS side | None in this repository. | DAAMS and the Data Holder Portal create the request. |
| TC-50 | Federated permit read by the orchestrator | Lake Admin/DAAMS side | Orchestrator part: `DaamsPermitsTests.Maps_DAAMS_answers`, `.Reads_the_hospitals_a_federated_permit_covers`, `.Sends_the_key_and_escapes_the_permit_id`. `TesRoutesTests.A_study_its_permit_does_not_cover_is_refused`. | The orchestrator sends its key in `X-API-Key`. It maps DAAMS's 404 to `permit_missing` and 401 to `permit_unavailable`. An active permit with no hospital list is refused as `permit_mismatch`. |
| TC-51 | Validation by the data holders before the permit | Lake Admin/DAAMS side | None in this repository. | The orchestrator uses only the hospitals that the permit lists. A refused hospital is therefore refused as `permit_mismatch` (TC-08). |
| TC-52 | Submission from the SPE, checked on synthetic data | Lake Admin/DAAMS side | Runner part: `test_check.py` (dry run on a synthetic dataset, prints the code hash), `test_scan.py: test_check_analysis_refuses_what_the_scan_finds`, `test_workbench.py: test_load_synthetic`. | The SPE folder, the synthetic copies, the creation of the version and the study page are in Lake Admin. |
| TC-53 | HDAB review of the pooled result before delivery | Lake Admin/DAAMS side | Orchestrator part: `FederatedStudyVersionTests.Each_released_hospitals_n_is_shown_masked_below_the_minimum`. `TesRoutesTests.A_stored_result_names_its_notes_for_DAAMS`. `AggregationTests.Acro_tables_are_pooled_and_small_cells_withheld` (withheld cells are `null`, not 0). `TesApiTests.Daams_submits_follows_and_fetches_its_single_hospital_result`. | The review, the final rejection and the delivery to the SPE are in Lake Admin. |

## Gaps that matter

1. **Mixed ACRO evidence fails the study (TC-37).** If one hospital sends ACRO tables and another sends none, the
   aggregator fails the study with `invalid_result`. The specification expects the node without ACRO to follow the
   normal control. Decide whether to change the code or the specification.
2. **The node keeps a released result (TC-34).** The specification expects the node to delete it. The code keeps it as
   the hospital's record of what left, and reports it as `kept`.
3. **Expired access token (TC-02).** No test proves that the orchestrator answers 401 to an expired token. No test
   checks that Keycloak's refusal event names the `kid`.
4. **Third-party verification (TC-40).** The procedure is documented, but no test or tool runs it from start to end.
5. **Bucket isolation and access audit (TC-31, TC-32).** Tests cover the upload policy and the separate networks. No test
   tries to read a hospital's bucket from outside, and no test checks the bucket's access log.
6. **Hospital-side comparison (TC-22).** No test has a hospital compare its own hash and signature with the audit.
7. **Deadline only in unit tests (TC-12).** The dev stack's 30-minute deadline protects the live demo. No integration
   test lets a node go silent until the deadline.
8. **Smaller differences.** An approval needs no grounds (TC-18). A one-hospital study with `aggregate()` runs it
   (TC-45). The daily warning for an expiring key has no test (TC-06).
9. **DAAMS evidence (TC-49 to TC-53).** These need DAAMS's own test evidence.

## How to run the evidence again

Run the commands from the repository root.

### Unit suites

```bash
dotnet test Submission/Submission.Api.Tests
dotnet test Agent/Agent.Api.Tests          # Docker tests skip without Docker and the runner image (runner/test.sh image)
dotnet test Egress/Data-Egress-API.Tests
runner/test.sh unit                        # extra arguments go to pytest, for example: runner/test.sh unit -k dataset
python3 -m unittest discover -s deploy/single-server/tests
```

To run one test class, add a filter, for example `dotnet test Submission/Submission.Api.Tests --filter "FullyQualifiedName~FederatedKeysTests"`.

### Integration tests

The integration tests need the dev stack. Some of them stand in for a hospital and encrypt its result, so they need the
`crypt4gh` CLI in the test container (see `dev/federated/README.md`, "Integration tests").

1. Start the dev stack:

   ```bash
   docker compose -f dev/federated/docker-compose.yml up -d --build
   ```

2. Wait until the Agent has polled (about two minutes).
3. Run the tests in the .NET SDK container, with the `crypt4gh` CLI installed from the Agent's pinned requirements:

   ```bash
   docker run --rm -v "$PWD":/src -w /src -e FEDERATED_STACK_HOST=host.docker.internal \
     mcr.microsoft.com/dotnet/sdk:10.0 bash -c '
       apt-get update -qq && apt-get install -y -qq python3-pip >/dev/null &&
       pip install --break-system-packages --require-hashes -r Agent/Agent.Api/Crypt4gh/requirements.txt &&
       dotnet test Tests/Federated.IntegrationTests'
   ```

If the stack is not running, every stack test is skipped. If a service, a login or a seed step is broken, every stack
test fails and names the problem.

### Demo

The demo needs the three simulated hospitals (profile `demo`) and most of an 8 GB Docker VM.

1. Stop other Docker stacks.
2. Start the stack and the three hospitals:

   ```bash
   docker compose -f dev/federated/docker-compose.yml --profile demo up -d --build
   ```

3. Wait until the Agents have polled (about two minutes).
4. Run the demo without pauses:

   ```bash
   cd dev/federated && ./demo.sh --unattended
   ```

The script exits with 1 if a step ends in an unexpected way. Without `--unattended`, it pauses between scenes and waits
for each hospital's reviewer in the review pages. `dev/federated/README.md` ("Demo") gives the checklist for a live
demonstration. `deploy/single-server/RUNBOOK.md` gives the command to run the same demo against a deployment.
