-- DMS-1781. Run only in a disposable, empty database. See README.md.
-- The wrapper rolls back the sample objects after one pass through the queries.
:ON ERROR EXIT
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;

CREATE TABLE persons(pid int PRIMARY KEY, label varchar(30) NOT NULL);
CREATE TABLE memberships(org int, pid int, PRIMARY KEY(org,pid));
CREATE TABLE attributes(
    pid int, org int, flag int, mail varchar(60), ident varchar(20),
    PRIMARY KEY(pid,org));
CREATE TABLE closure(district int, org int, PRIMARY KEY(district,org));
INSERT INTO closure VALUES(910,111),(920,222);
INSERT INTO persons SELECT value,CONCAT('n',value%97) FROM generate_series(1,10000);
INSERT INTO memberships
SELECT 111,pid FROM persons WHERE pid<=6000
UNION ALL
SELECT 222,pid FROM persons WHERE pid>4000;
INSERT INTO attributes
SELECT pid,org,CASE WHEN org=222 THEN 1 ELSE pid%2 END,
       CASE WHEN org=222 THEN CONCAT('u',pid%43,'@example.org') END,
       CASE WHEN org=222 THEN CONCAT('x',pid) END
FROM memberships;
GO
CREATE VIEW exposed AS
SELECT m.org, m.pid, p.label, a.flag, a.mail, a.ident
FROM memberships m
JOIN persons p ON p.pid=m.pid
LEFT JOIN attributes a ON a.org=m.org AND a.pid=m.pid;
GO
CREATE TABLE flat(
    org int, pid int, label varchar(30), flag int, mail varchar(60), ident varchar(20),
    PRIMARY KEY(org,pid));
INSERT INTO flat SELECT * FROM exposed;

-- Live joins for district A
SELECT COUNT(*)
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM (
        SELECT m.org, m.pid, p.label, a.flag, a.mail, a.ident
        FROM memberships m
        JOIN persons p ON p.pid=m.pid
        LEFT JOIN attributes a ON a.org=m.org AND a.pid=m.pid
    ) v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) agg;
SELECT *
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM (
        SELECT m.org, m.pid, p.label, a.flag, a.mail, a.ident
        FROM memberships m
        JOIN persons p ON p.pid=m.pid
        LEFT JOIN attributes a ON a.org=m.org AND a.pid=m.pid
    ) v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) x
ORDER BY sortkey COLLATE Latin1_General_100_BIN2,pid OFFSET 100 ROWS FETCH NEXT 50 ROWS ONLY;

-- Ordinary view for district A
SELECT COUNT(*)
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM exposed v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) agg;
SELECT *
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM exposed v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) x
ORDER BY sortkey COLLATE Latin1_General_100_BIN2,pid OFFSET 100 ROWS FETCH NEXT 50 ROWS ONLY;

-- Refreshed table for district A
SELECT COUNT(*)
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM flat v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) agg;
SELECT *
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM flat v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) x
ORDER BY sortkey COLLATE Latin1_General_100_BIN2,pid OFFSET 100 ROWS FETCH NEXT 50 ROWS ONLY;

-- Refreshed table with current membership check for district A
SELECT COUNT(*)
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM (
        SELECT f.* FROM flat f
        WHERE EXISTS (SELECT 1 FROM memberships m WHERE m.org=f.org AND m.pid=f.pid)
    ) v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) agg;
SELECT *
FROM (
    SELECT pid, MAX(flag) AS flag, MAX(mail) AS mail, MAX(ident) AS ident,
           COALESCE(MAX(mail),MAX(label)) AS sortkey
    FROM (
        SELECT f.* FROM flat f
        WHERE EXISTS (SELECT 1 FROM memberships m WHERE m.org=f.org AND m.pid=f.pid)
    ) v
    WHERE org IN (SELECT org FROM closure WHERE district IN (910))
    GROUP BY pid
) x
ORDER BY sortkey COLLATE Latin1_General_100_BIN2,pid OFFSET 100 ROWS FETCH NEXT 50 ROWS ONLY;

-- Additional check after the timed workload. Remove two B memberships without refreshing flat.
-- For both districts, the stored table still has 10000 people. The recheck leaves 9999.
DELETE FROM memberships WHERE org = 222 AND pid IN (4001, 6001);
SELECT COUNT(DISTINCT pid) AS stored FROM flat;
SELECT COUNT(DISTINCT f.pid) AS rechecked
FROM flat f
WHERE EXISTS (SELECT 1 FROM memberships m WHERE m.org = f.org AND m.pid = f.pid);

ROLLBACK;
