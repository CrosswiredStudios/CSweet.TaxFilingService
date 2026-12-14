# Service boundaries and release gates

## Data and trust

`DraftReader.Project` runs locally. It checks the review marker and edition, selects the numeric federal rows and optionally one state row, and discards the rest of the conversation. The selected operator receives those numbers during staging. Use only synthetic examples. The service cannot determine whether a caller has disguised real data as test data.

`ServiceHost` accepts only the simulation mode. It checks the chosen instance and a role-specific random credential, bounds input size and rate, disables response caching and rejects duplicate or unknown JSON properties. Credentials are hashed in the operator profile. Rejecting extra fields and checking the caller are separate from validating the figures in `Rules.Check`. The approval digest covers this operator, account, submission, case, federal parent and the exact numeric projection. Use distinct operator credentials and a dedicated local client for each role.

The ledger contains record IDs, account and case IDs, the revision digest, approval roles, times, status and simulated references. No raw draft, return lines, IPs or signing secrets are stored in the ledger. Metadata and hashes are sensitive. Protect the machine, logs and backups. The database uses normal SQLite storage and relies on host volume encryption. The current version has no automatic record purge. Keep experimental data separate. Do not enable request-body logging, external telemetry or include the credentials in tickets.

## Transaction boundaries

1. `SubmissionFlow.Stage` validates before writing. A unique owner/request key maps a retry to one receipt. The active slot is unique per account, stable case, year, form and jurisdiction. A state submission must point to a simulated federal acceptance under the same account and case, with identical federal content.
2. `SubmissionFlow.Approve` binds each role's decision to the digest. The last required decision queues a due entry and writes its change event in one transaction. Pending approvals expire after 30 minutes. A rule edition change expires unsent work. A cancelled, expired or rejected return needs a new attempt.
3. `Pump` receives an in-process wake hint and checks the durable due index at startup and on a bounded interval. `Dispatcher` atomically claims a 30-second lease. The local receiving simulator has a separate commit keyed by submission ID. A crashed or timed-out claim resumes with status lookup only. A stale worker cannot finalize a newer lease.
4. Unresolved work stops in `NeedsReview` after five attempts. Only `filer` can ask for a further lookup. No result is equivalent to permission to resend. A crash between claim and first send can leave a record locked without a receipt. Preserve evidence for operator investigation.
5. The account-scoped `changes` feed is the durable notification log. Treat entries as hints. Cursor gaps can occur because IDs are global. Re-read the receipt before presenting current status. Avoid destructive restores of an old ledger because it can lose idempotency history.

## HTTP contract

The service exposes `GET /health` for process health. All paths below use `/simulation/v1`, the bearer credential and `X-Filing-Instance`. The caller cannot supply its account or role in the JSON. Pass an explicit operator HTTPS origin to the client. No redirect or cloud fallback is supported.

| Method | Relative path | Input or result |
| --- | --- | --- |
| GET | /info | Instance, mode, protocol, edition hashes and simulation jurisdictions |
| POST | /submissions | StageRequest with a synthetic flag and numeric packet |
| GET | /submissions/{id} | Current receipt for the authenticated account |
| POST | /submissions/{id}/approve | Approval with digest and explicit simulation confirmation |
| POST | /submissions/{id}/cancel | Pending submission only |
| POST | /submissions/{id}/reconcile | Filer lookup only after automatic recovery |
| GET | /changes?after=0 | Ordered page and next cursor |

Check 400 for malformed content, 401 or 403 for access problems, 404 for absent or inaccessible records, 409 for conflicts and 429 for throttling. On an uncertain result, read status or replay the exact original staging request. The API does not accept a destination URL, return XML, identity, payment token or attachments.

## Production is a separate release

Keep the synthetic profile, ledger, keys and reference namespace separate from future approval testing and production. The design deliberately omits a live mode. The operator would need to establish the correct provider roles, tested products, security and privacy controls and state-specific participation. An independently hosted simulator inherits no provider approval or transmission keys.

- Review the operator's provider roles and products with the [IRS e-file application](https://www.irs.gov/pub/irs-pdf/p3112.pdf). Track federal testing, approved software versions and enrollment using [IRS provider services](https://www.irs.gov/tax-professionals/e-file-provider-services).
- Implement a separate, versioned production intake with full signed returns, independently verified identities and authority, appropriate taxpayer consent, fraud controls, original filing network context, retention, required notices and reconciliation. Resolve the applicable rules for [individual](https://www.irs.gov/pub/irs-pdf/p1345.pdf) and [business](https://www.irs.gov/pub/irs-pdf/p4163.pdf) returns separately.
- Validate authoritative XML schemas and agency business rules, run official assurance tests, protect production keys with managed signing infrastructure, and complete operational, security and legal review. Test disaster recovery, uncertain acknowledgments, correction windows, monitoring and abuse handling. An agency acceptance is separate from delivery or an HTTP success.
- Enable each jurisdiction only once its own requirements are satisfied. For example, see [California developer participation](https://www.ftb.ca.gov/tax-pros/efile/efile-for-developers.html). Simulator support for an arithmetic worksheet cannot establish state approval.
- The CLI and SDK are the integration surface in this version. A production Finance interface still needs an operator selection and independent trusted review and signature ceremony outside agent chat. Never place approval credentials in agent state, prompts or model inputs.
