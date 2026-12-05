-- Shared with the disposable YSQL CI gate. Check all tablets of this exact table.
SELECT count(*), count(*) FILTER (
    WHERE tablet_state = 'RUNNING'
      AND cardinality(replicas) = 1
      AND leader = ANY(replicas)
)
FROM pg_catalog.yb_tablet_metadata
WHERE db_name = current_database()
  AND oid = 'public.taskforge_k3s_lab_write_probe'::regclass;
