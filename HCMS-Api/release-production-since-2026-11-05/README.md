# DMS - database scripts for production, everything since the 2026-11-05 build

Last production build: **2026-11-05** (its database script was `db-production-release-2026-11-04.sql`).
This folder holds ONLY what changed in the database after that build, so production is brought level by running these scripts,
not by moving a whole database. Collected 2026-11-14 and checked against UAT (`ATCO_DMS` on 10.10.0.80).

If a later observation needs another script, it is added here and listed in the table below.

## Run order

Take the client's OWN production backup first (`pg_dump -Fc`). Never restore a UAT backup over production.
Run each file against the production DMS (Postgres) database, e.g. `psql -h <host> -U <user> -d <database> -f <file>`.

| # | When | File | What it does | Safe to run twice |
|---|------|------|--------------|-------------------|
| 1 | before deploying the new backend | `1_before-deploy_head-approver-step.sql` | Adds `WorkflowStepDefinitions.HeadScope` and the table `WorkflowHeadRoleRules` (seeded for every company). Needed by the Approval Workflow Policy screens (Head of Division / Department / Sub-Department). | yes |
| 2 | before deploying | `2_before-deploy_periodic-review.sql` | Creates `DocumentReviews` (periodic review: Re-approve without change, now the "Due for Review" filter of the Pending tab). | yes |
| 3 | before deploying | `3_before-deploy_resigned-employees-in-step-view.sql` | Replaces the view `Vw_WorkflowStepDefinitions`: employees with Active = 2 (resigned, still in notice) count as current staff. Same columns as before. | yes |
| 4 | before deploying | `4_before-deploy_inbox-obsoleted-documents.sql` | Replaces `fn_get_my_inbox_documents` (same signature, one change: it reads `Vw_Documents_All`) so an OBSOLETED document stays visible in My Approvals > Approved. Stops with a clear error if `Vw_Documents_All` does not exist (it is created by the 10-28 sync script). | yes |
| 7 | before deploying | `7_before-deploy_attribute-mandatory-blank-levels.sql` | Document Attribute > Mandatory: lets a cabinet level be blank ("All"). Without it saving a row fails. | yes |
| - | deploy | new backend + new frontend | See "Code-only changes" and the deployment notes below. | |
| 5 | after deploying | `5_after-deploy_fix-false-reverted-versions.sql` | Repairs revisions the old release numbered 2.1 / marked "Reverted" by mistake. Run PART 1 (read-only) and look at the list. PART 2 ends in `ROLLBACK`: change the last line to `COMMIT` only if the list is what you expect. If PART 1 lists nothing, skip it. | yes |
| 6 | after deploying | `6_after-deploy_versions-with-decimal.sql` | Documents brought in by Active Archival upload or Bulk Import kept the version as typed ("4", "3"). Adds ".0" to whole-number versions ("4.0"). | yes |
| opt | any time | `OPTIONAL_orphan-policies.sql` | Policies written for a Division / Department / Sub-Department that was deleted afterwards (never used). PART 1 is read-only; PART 2 ends in `ROLLBACK`. Decide first whether to delete or move the approvers. | yes |

Steps 1-4 are additive or same-shape replacements, so they are safe before the new backend is deployed (the old backend ignores them).
Steps 5-6 go after the deploy because the old backend would write the same bad data again.

## What is NOT in this folder, on purpose
- `release-2026-11-14/*` and `db-fix-2026-11-10-broken-pasted-tables-version-68.sql`: UAT-only data repairs (they name UAT rows: document 27, version 68).
- `db-reset-go-live-data.sql`, `test-data-*.sql`, `diag-*.sql`, `qa-*.sql`: not for production.
- No script for the 10-16 / 10-17 / 10-28 items: they were already part of the 5 Nov release.

## Which change needs a script (everything completed after the 5 Nov build)

| Observation / new requirement | Database script |
|---|---|
| Head of Division / Department / Sub-Department as approval authority (incl. HR reporting-line fallback) | 1 |
| Periodic review: Due for Review (Re-approve without change); later moved to a Filter in the Pending tab | 2 |
| Resigned-but-not-separated employees (Active = 2) treated as current | 3 |
| NEW REQUIREMENT 2026-11-12: obsoleted documents visible in My Approvals with their approval history | 4 |
| Version numbers always `x.y` (Active Archival upload and Bulk Import) | 6 (+ code) |
| Revision wrongly numbered 2.1 / false "Reverted" row | 5 (data repair) + code |
| NEW REQUIREMENT 2026-11-12: Request Type column in My Approvals (New / Revision / Obsoletion; Revised / Obsoleted on the Approved tab), coloured pills, working server sort | none |
| NEW REQUIREMENT 2026-11-12: My Observations column in My Approvals | none |
| NEW REQUIREMENT 2026-11-12: Revision History link in My Approvals (Revision and Obsoletion rows, documents and requests) | none |
| NEW REQUIREMENT: added roles hidden from the Role dropdown (Distribution List / Document Users, same cabinet; also for rows loaded from the server) | none |
| Ad-hoc approver kept in the workflow after a revert | none |
| Newest approvals first by default; sort on every My Approvals column | none |
| Distribution List: Role as first column (modal, Word download, preview); Supersede = previous version on revision | none |
| Distribution List "All": shown as one "All" row (not hundreds of roles); retrieval status for "All" in one click | none |
| Word download: Distribution List / Document Users full width | none |
| Uploaded Word tables keep their border look in the editor and in the downloaded document (needs `npm install`: `jszip` is now a direct dependency) | none |
| Rich text editor keeps Word tables as they are: merged cells, column widths, lists inside cells, back-to-back tables, auto-numbering (editor now uses `quill-table-better`; the .docx upload is read by our own reader (`mammoth` removed) and keeps colours, sizes, fonts, alignment, indents, spacing, numbering, cell borders/shading; the Word export reads the same) | none |
| Text **copied from Word (or Google Docs, web pages, Excel, VS Code) and pasted** into the editor is converted like an uploaded .docx (tables with widths/borders/shading, merged cells, numbering and lists, fonts, sizes, colours, alignment, indents, spacing, page breaks); front-end only (`word-html-paste.ts`). Pictures inside pasted Word content cannot be read by the browser (use Insert image) | none |
| Download: content tables, template content box, footer signature block and lists take the exact width and position of the header box; Preview keeps paragraph / bullet indents | none |
| Document Attribute > Mandatory (cabinet wise): add, edit and delete of a row | 7 |
| Approval Workflow rename (was Signing Authorities); popup tables: search, sort, two-line date-time; no column filters; tighter column widths; modal close hover | none |
| Emails: "DOCUMENT MANAGEMENT SYSTEM" badge removed | none |
| Dashboard: reverted documents navigate to the Draft/Reverted tab | none |
| "Upload Drafted Document (DOCX/PDF)" label shortened; NG8113 warning removed | none |

## Deployment notes (not database)
- Do NOT deploy the local `appsettings.json` (it points at UAT / local databases).
- Backend must be redeployed (sort whitelists, request target document id, ad-hoc carry-over, Word merge, notifications, retrieval of "All" rows).
- Frontend: run `npm install` first (new direct dependencies `jszip` and `quill-table-better`; this project needs `npm install --legacy-peer-deps` because of the existing ngx-quill / Angular peer conflict), then build.
- Documents saved BEFORE this release keep the table layout they were saved with; to get the faithful table, upload the Word file again.

## Checks after running (all read-only)
```sql
-- 1: expect 1 column row and a populated rules table
SELECT column_name FROM information_schema.columns WHERE table_name = 'workflowstepdefinitions' AND column_name = 'headscope';
SELECT COUNT(*) FROM WorkflowHeadRoleRules;
-- 2
SELECT to_regclass('public.documentreviews') IS NOT NULL AS documentreviews_exists;
-- 4: expect true
SELECT pg_get_functiondef('public.fn_get_my_inbox_documents(integer,text,text,text,text,text,text,text)'::regprocedure) ILIKE '%vw_documents_all%';
-- 6: expect 0
SELECT COUNT(*) FROM DocumentVersions WHERE Version !~ '^[0-9]+\.[0-9]+$';
```
