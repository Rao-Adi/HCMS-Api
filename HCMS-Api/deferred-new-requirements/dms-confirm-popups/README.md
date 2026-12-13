# DMS confirm popups (new look) -- saved for a future New Requirement

Built 2026-12-14 and then reverted from the working tree at the user's request. Not committed anywhere.
Frontend only (ESS-v4_5). `tsc` and `ng build --configuration development` passed; never checked in a browser.

## What it does
One shared popup (coloured icon badge, bold title, message, optional note box, optional reason box, one wide action button, X)
replacing `modal.confirm(...)` in DMS: Confirm Delete / Confirm Update (editable grid), Authorize / Reject Document
(post-training authorization), Re-approve (Due for Review), Clear all distribution rows, Delete Uncontrolled Document,
Delete Alert, Clear All Data, SOP-training score warning.

Behaviour change to agree with the client: **Reject now requires a reason**, which is sent as the rejection observation
(was the fixed text "REJECTED via post-training screen"). Wording "Approve" became "Authorize" on that screen.

## Files
- `files/dms-confirm.ts` -> goes to `src/app/shared/dms-confirm/dms-confirm.ts` (new file)
- `dms-confirm-popups.patch` -> the 8 call-site changes, `git apply` from the ESS_V4.5_AppB repo root
- `due-for-review.ts.diff-includes-preview-link-change.patch` -> the Due for Review change. It also contains the Document
  Name preview-link change, which is NOT reverted and is already in the tree; apply only the popup hunks by hand
  (`files/due-for-review.ts.after` is the full file with both).

## Not touched
Observation dialog (its Submit / Save Observation note stays), Preview and other informational modals.
