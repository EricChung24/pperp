-- =====================================================================
-- 已經有資料的資料庫，用這個檔補上 2026-12-23 巡檢加的索引（不會動到資料）。
-- 新裝的資料庫跑 schema.sql 就有了，不用跑這個。
--   psql -d pperp -f database/upgrade-2026-12-23.sql
-- 注意：如果 users 裡有兩個信箱只差大小寫，第一行會失敗，要先把其中一個改掉。
-- =====================================================================
SET search_path = pperp;

CREATE UNIQUE INDEX IF NOT EXISTS users_email_lower_uq ON users (lower(email));
CREATE INDEX IF NOT EXISTS stock_balances_lot_idx  ON stock_balances (lot_id);
CREATE INDEX IF NOT EXISTS inspections_pending_idx ON inspections (created_at) WHERE status = 'pending';
CREATE INDEX IF NOT EXISTS inspections_lot_idx     ON inspections (lot_id);
CREATE INDEX IF NOT EXISTS return_lines_lot_idx    ON return_lines (lot_id);
CREATE INDEX IF NOT EXISTS lot_events_lot_idx      ON lot_events (lot_id, occurred_at);
