-- UAT, 2026-11-14 -- RUN THIS (1 of 2). Repairs the false "Reverted" version pair found on UAT: document IT-POL-001
-- (version 2.0 shown as "Reverted", live version 2.1 -> becomes 2.0). Source: release-2026-11-09/2_after-deploy_fix-false-reverted-versions.sql,
-- PART 2 unchanged except the last line is COMMIT. Safe to run twice (the second time nothing matches). The old rows are copied to
-- DocumentVersions_fix_20261108 first. Expected output: NOTICE "Document 27 ... 2.1 (live) renumbered to 2.0 ..." and "Pairs repaired: 1".
-- Database: ATCO_DMS.

BEGIN;

CREATE TABLE IF NOT EXISTS DocumentVersions_fix_20261108 AS SELECT * FROM DocumentVersions WHERE FALSE;

DO $$
DECLARE
    rec RECORD;
    fixed INT := 0;
BEGIN
    LOOP
        -- One pair per pass, the LAST one of a chain first, so 2.0 R / 2.1 R / 2.2 live collapses to a single 2.0.
        SELECT r.Id AS r_id, n.Id AS n_id, r.Version AS r_version, n.Version AS n_version, r.DocumentId, r.CompanyId
          INTO rec
        FROM DocumentVersions r
        JOIN LATERAL (
            SELECT x.* FROM DocumentVersions x
            WHERE x.CompanyId = r.CompanyId AND x.DocumentId = r.DocumentId AND x.Id > r.Id AND COALESCE(x.IsDeleted, FALSE) = FALSE
            ORDER BY x.Id LIMIT 1
        ) n ON TRUE
        WHERE r.ArchiveReason = 'Reverted' AND r.VersionType = 3 AND COALESCE(r.IsDeleted, FALSE) = FALSE
          AND r.Version ~ '^[0-9]+\.[0-9]+$' AND n.Version ~ '^[0-9]+\.[0-9]+$'
          AND split_part(n.Version, '.', 1) = split_part(r.Version, '.', 1)
          AND split_part(n.Version, '.', 2)::int = split_part(r.Version, '.', 2)::int + 1
          AND EXISTS (SELECT 1 FROM DocumentStateHistory h JOIN DocumentStates s ON s.Id = h.ToStateId
                      WHERE h.CompanyId = r.CompanyId AND h.DocumentId = r.DocumentId AND s.Code = 'EFFECTIVE' AND h.ChangedAt < r.CreatedAt)
          AND NOT EXISTS (SELECT 1 FROM DocumentStateHistory h
                          WHERE h.CompanyId = r.CompanyId AND h.DocumentId = r.DocumentId
                            AND h.ToStateId = 1 AND h.WorkflowExecutionId IS NOT NULL
                            AND h.ChangedAt >= r.CreatedAt AND h.ChangedAt <= n.CreatedAt)
        ORDER BY r.Id DESC
        LIMIT 1;

        EXIT WHEN NOT FOUND;

        INSERT INTO DocumentVersions_fix_20261108 SELECT * FROM DocumentVersions WHERE Id IN (rec.r_id, rec.n_id);

        UPDATE DocumentVersions SET IsDeleted = TRUE, IsActive = FALSE, LastModifiedAt = NOW(), LastModifiedBy = 'data-fix-20261108'
         WHERE Id = rec.r_id;
        UPDATE DocumentVersions SET Version = rec.r_version, LastModifiedAt = NOW(), LastModifiedBy = 'data-fix-20261108'
         WHERE Id = rec.n_id;

        fixed := fixed + 1;
        RAISE NOTICE 'Document %: version % (live) renumbered to %, false "Reverted" row % removed from the history',
            rec.DocumentId, rec.n_version, rec.r_version, rec.r_id;
    END LOOP;

    RAISE NOTICE 'Pairs repaired: %', fixed;
END $$;

-- What the affected documents' versions look like now (compare with PART 1):
SELECT d.DocumentNumber, v.Id, v.Version, v.VersionType, v.IsActive, v.ArchiveReason, COALESCE(v.IsDeleted, FALSE) AS removed
FROM DocumentVersions v
JOIN Documents d ON d.Id = v.DocumentId AND d.CompanyId = v.CompanyId
WHERE v.DocumentId IN (SELECT DocumentId FROM DocumentVersions_fix_20261108)
ORDER BY d.DocumentNumber, v.Id;

COMMIT;
