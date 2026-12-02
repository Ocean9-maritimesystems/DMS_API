-- 039_ManualVersion_CreatedDate.sql  (office database) - optional, safe to run again.
-- Version 1.0 of a manual was saved without its created date. It was made in the same step as the manual, so the
-- manual's CreatedDate is the right value. Published / released details of those old versions were not recorded
-- anywhere, so they are left empty rather than guessed.
UPDATE v
   SET v.CreatedDate = m.CreatedDate
  FROM dbo.DM_ManualVersion v
  JOIN dbo.DM_Manual m ON m.DM_ManualID = v.DM_ManualID
 WHERE v.CreatedDate IS NULL
   AND m.CreatedDate IS NOT NULL
   AND v.Version = '1.0';

SELECT @@ROWCOUNT AS VersionsUpdated;
