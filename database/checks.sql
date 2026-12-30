-- =====================================================================
-- PPERP 檢查：跑完 schema.sql、seed.sql 之後執行
-- 第一段：文件裡的 9 個常用查詢（用範例資料的編號帶入）
-- 第二段：對帳，兩個數字都應該是 0
-- 第三段：故意違反規則，每一項都應該印出「通過」（代表被資料庫擋下）
-- 第三段只做測試，最後會整個撤銷，不會改到資料
-- =====================================================================
SET search_path TO pperp;
SET timezone TO 'Asia/Taipei';
\echo '--- 1 品項 STM32F103C8T6 在哪些格'
SELECT l.code AS 儲位, t.code AS 批, t.status AS 批狀態, t.track_date AS 追蹤日期,
       b.qty_on_hand_base AS 在庫, b.qty_reserved_base AS 已預留,
       CASE WHEN t.status = 'available' AND l.zone_type = 'storage' AND l.is_pickable
            THEN b.qty_on_hand_base - b.qty_reserved_base ELSE 0 END AS 可賣
FROM stock_balances b JOIN locations l ON l.id = b.location_id JOIN lots t ON t.id = b.lot_id
WHERE b.item_id = 1101 AND b.qty_on_hand_base > 0 ORDER BY t.track_date;
\echo '--- 2 網站可賣量'
SELECT b.item_id, SUM(b.qty_on_hand_base - b.qty_reserved_base) AS 可賣量
FROM stock_balances b JOIN locations l ON l.id = b.location_id AND l.zone_type = 'storage' AND l.is_pickable
JOIN lots t ON t.id = b.lot_id AND t.status = 'available'
WHERE b.item_id = ANY(ARRAY[1101,1201,1302,1401,1501]) GROUP BY b.item_id ORDER BY 1;
\echo '--- 3 挑批（DC 兩年內）'
BEGIN;
SELECT b.id, b.lot_id, b.location_id, b.qty_on_hand_base - b.qty_reserved_base AS 可用
FROM stock_balances b JOIN lots t ON t.id = b.lot_id JOIN locations l ON l.id = b.location_id
WHERE b.item_id = 1101 AND t.status = 'available' AND t.is_split = false AND l.zone_type = 'storage' AND l.is_pickable
  AND t.track_date >= current_date - interval '24 months' AND b.qty_on_hand_base > b.qty_reserved_base
ORDER BY t.track_date, t.id FOR UPDATE OF b;
\echo '--- 3b 美妝：至少剩 180 天'
SELECT b.lot_id, t.track_date FROM stock_balances b JOIN lots t ON t.id = b.lot_id
WHERE b.item_id = 1401 AND t.status = 'available' AND t.track_date >= current_date + 180 AND b.qty_on_hand_base > b.qty_reserved_base;
COMMIT;
\echo '--- 4 原廠批號 5B0811 往下追'
WITH RECURSIVE tree AS (SELECT id FROM lots WHERE supplier_lot_no = '5B0811' UNION ALL SELECT c.id FROM lots c JOIN tree p ON c.parent_lot_id = p.id)
SELECT so.code AS 訂單, p.name AS 客戶, s.shipped_at AS 出貨時間, sl.qty_base AS 數量
FROM shipment_lines sl JOIN shipments s ON s.id = sl.shipment_id AND s.status = 'shipped'
JOIN sales_orders so ON so.id = s.so_id JOIN partners p ON p.id = so.customer_id WHERE sl.lot_id IN (SELECT DISTINCT id FROM tree);
\echo '--- 5 訂單 1 往上追'
WITH RECURSIVE up AS (
  SELECT t.id, t.code, t.parent_lot_id, t.receipt_line_id FROM lots t JOIN shipment_lines sl ON sl.lot_id = t.id JOIN shipments s ON s.id = sl.shipment_id WHERE s.so_id = 1
  UNION ALL SELECT p.id, p.code, p.parent_lot_id, p.receipt_line_id FROM lots p JOIN up ON up.parent_lot_id = p.id)
SELECT up.code AS 批, po.code AS 採購單, sup.name AS 供應商, r.code AS 收貨單
FROM up JOIN receipt_lines rl ON rl.id = up.receipt_line_id JOIN receipts r ON r.id = rl.receipt_id
JOIN purchase_orders po ON po.id = r.po_id JOIN partners sup ON sup.id = po.supplier_id;
\echo '--- 6 R-0102 履歷'
SELECT m.moved_at AS 時間, m.move_type AS 動作, f.code AS 從, t.code AS 到, m.qty_base AS 數量, m.doc_type, m.doc_id, u.name AS 誰
FROM stock_moves m LEFT JOIN locations f ON f.id = m.from_location_id LEFT JOIN locations t ON t.id = m.to_location_id
JOIN users u ON u.id = m.user_id WHERE m.lot_id = 2 ORDER BY m.moved_at;
\echo '--- 7 建議採購'
WITH avail AS (SELECT b.item_id, SUM(b.qty_on_hand_base - b.qty_reserved_base) AS qty FROM stock_balances b JOIN lots t ON t.id = b.lot_id AND t.status = 'available' GROUP BY b.item_id),
incoming AS (SELECT pl.item_id, SUM(pl.qty_base - pl.qty_received_base) AS qty FROM purchase_order_lines pl JOIN purchase_orders po ON po.id = pl.po_id WHERE po.status IN ('approved', 'partially_received') GROUP BY pl.item_id)
SELECT i.code AS 品項, COALESCE(a.qty, 0) AS 可用量, COALESCE(n.qty, 0) AS 在途量,
 CEIL((i.max_qty - COALESCE(a.qty, 0) - COALESCE(n.qty, 0)) / COALESCE(i.std_pack_qty, 1)) * COALESCE(i.std_pack_qty, 1) AS 建議量
FROM items i LEFT JOIN avail a ON a.item_id = i.id LEFT JOIN incoming n ON n.item_id = i.id
WHERE i.is_active AND i.min_qty IS NOT NULL AND COALESCE(a.qty, 0) + COALESCE(n.qty, 0) < i.min_qty;
\echo '--- 8 拆封快超時'
SELECT t.code AS 批, i.code AS 品項, t.exposure_deadline > now() AS 還沒過期 FROM lots t JOIN items i ON i.id = t.item_id
WHERE t.exposure_deadline < now() + interval '4 hours' AND t.status = 'available' ORDER BY t.exposure_deadline;
\echo '--- 9 逾期應收'
SELECT p.name AS 客戶, e.doc_type, e.doc_id, e.amount AS 金額, e.due_date AS 到期日 FROM account_entries e JOIN partners p ON p.id = e.partner_id
WHERE e.kind = 'receivable' AND e.status = 'open' AND e.due_date < current_date ORDER BY e.due_date;
\echo '--- 對帳：餘額 = 流水加總'
SELECT count(*) AS 對不上的格數 FROM (
  SELECT item_id, lot_id, loc, SUM(q) q FROM (
    SELECT item_id, lot_id, to_location_id loc, qty_base q FROM stock_moves WHERE to_location_id IS NOT NULL
    UNION ALL SELECT item_id, lot_id, from_location_id, -qty_base FROM stock_moves WHERE from_location_id IS NOT NULL) x
  GROUP BY 1,2,3) m
FULL JOIN stock_balances b ON b.item_id = m.item_id AND b.lot_id = m.lot_id AND b.location_id = m.loc
WHERE COALESCE(m.q,0) <> COALESCE(b.qty_on_hand_base,0);
\echo '--- 對帳：已預留 = 有效預留加總'
SELECT count(*) AS 對不上的格數 FROM stock_balances b
LEFT JOIN (SELECT item_id, lot_id, location_id, SUM(qty_base) q FROM reservations WHERE status='active' GROUP BY 1,2,3) r
  USING (item_id, lot_id, location_id)
WHERE b.qty_reserved_base <> COALESCE(r.q,0);

\echo '--- 規則測試（應該全部「通過」）'
BEGIN;
CREATE TEMP TABLE rule_results (no int, rule text, result text);

CREATE FUNCTION pg_temp.expect_error(p_no int, p_rule text, p_sql text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
  BEGIN
    EXECUTE p_sql;
    INSERT INTO rule_results VALUES (p_no, p_rule, '沒擋下（有問題）');
  EXCEPTION WHEN OTHERS THEN
    INSERT INTO rule_results VALUES (p_no, p_rule, '通過：' || SQLERRM);
  END;
END $$;

DO $d$ BEGIN PERFORM pg_temp.expect_error(1,  '流水不能改',               $q$UPDATE stock_moves SET qty_base = 1 WHERE id = 1$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(2,  '隔離中的批不能預留',       $q$INSERT INTO reservations (so_line_id, item_id, lot_id, location_id, qty_base) VALUES (9, 1101, 3, 3, 10)$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(3,  '預留不能超過在庫',         $q$INSERT INTO reservations (so_line_id, item_id, lot_id, location_id, qty_base) VALUES (9, 1101, 2, 11, 99999)$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(4,  '搬出不能比在庫多',         $q$INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, qty_base, doc_type, doc_id, user_id) VALUES ('scrap', 1101, 1, 12, 99999, 'stock_count', 1, 3)$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(5,  '不能自己簽自己',           $q$INSERT INTO approvals (doc_type, doc_id, requested_by, approver_id, status, decided_at) VALUES ('purchase_order', 8, 2, 2, 'approved', now())$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(6,  '同一個手機操作只記一次',   $q$INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base, doc_type, doc_id, user_id, client_op_id) VALUES ('transfer', 1102, 4, 11, 12, 1, 'transfer', 1, 3, '00000000-0000-0000-0000-000000000001'), ('transfer', 1102, 4, 11, 12, 1, 'transfer', 1, 3, '00000000-0000-0000-0000-000000000001')$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(7,  '已出貨不能作廢',           $q$UPDATE shipments SET status = 'void', voided_at = now(), void_reason = 'test' WHERE id = 1$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(8,  '拆封的拆零小包不能再賣',   $q$INSERT INTO return_lines (return_id, line_no, item_id, uom_id, qty, qty_base, lot_id, shipment_line_id, disposition) VALUES (1, 9, 1101, 1, 10, 10, 14, 1, 'restock')$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(9,  '完成的收貨明細不能改',     $q$UPDATE receipt_lines SET qty = 3 WHERE id = 1$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(10, '拆零子批不能改回整包',     $q$UPDATE lots SET is_split = false WHERE id = 14$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(11, '同時只能一個模板在用',     $q$UPDATE industry_profile SET is_active = true WHERE id = 2$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(12, '凍結的批不能出貨',         $q$UPDATE lots SET status = 'frozen' WHERE id = 9; INSERT INTO shipment_lines (shipment_id, line_no, item_id, uom_id, qty, qty_base, so_line_id, lot_id, from_location_id) VALUES (4, 9, 1401, 4, 1, 1, 6, 9, 16)$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(13, '超商取貨一定要填門市',     $q$INSERT INTO sales_orders (code, customer_id, channel_id, shipping_method) VALUES ('SO-TEST', 502, 1, 'store_pickup')$q$); END $d$;
DO $d$ BEGIN PERFORM pg_temp.expect_error(14, '換替代料一定要客戶同意',   $q$INSERT INTO sales_order_lines (so_id, line_no, item_id, uom_id, qty, qty_base, unit_price, substitute_of_item_id) VALUES (7, 9, 1103, 1, 1, 1, 60, 1101)$q$); END $d$;

SELECT no AS 項次, rule AS 規則, result AS 結果 FROM rule_results ORDER BY no;
ROLLBACK;
