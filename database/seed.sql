-- =====================================================================
-- PPERP 範例資料：五個產業模板各走幾張單
-- 先跑 schema.sql，再跑這個檔案：psql -d pperp -f seed.sql
-- 所有公司、人名、料號都是虛構的。
-- 庫存數字不直接寫，只寫 stock_moves，即時餘額由觸發器自動算。
-- =====================================================================

SET search_path TO pperp;
BEGIN;

-- ---------------------------------------------------------------------
-- 使用者與角色
-- ---------------------------------------------------------------------
-- 範例帳號的密碼都是 demo1234（存的是加鹽雜湊，不是原文）
INSERT INTO users (id, email, name, password_hash) VALUES
  (1, 'admin@example.com',      '系統管理員', 'pbkdf2-sha256$100000$BaBy8sizEybIxsd5TZJnaw==$RHYvauWWYHJEj5l8j4jdhCBlYkOyhtnNHbZvJxvdvl4='),
  (2, 'purchaser@example.com',  '林採購',     'pbkdf2-sha256$100000$5wMnZBxuNzLtR7mN435jVg==$8CNK7guYswhyoTUhgRbL9lLJRQjZsY8SaB/M3mK3Jmo='),
  (3, 'warehouse@example.com',  '陳倉管',     'pbkdf2-sha256$100000$QdjuzAsa1kGR24udVJxR+g==$RfG82Vle6Zbc5yB5g/rouxXbumIIZ0t273e2mZgqjFk='),
  (4, 'qc@example.com',         '黃品檢',     'pbkdf2-sha256$100000$+Vj0LZz2nLhojqVccMJizw==$O+zUCiuC0lsMsLxfifJBSnto8QxRqJ2KeEj/i+41LnM='),
  (5, 'sales@example.com',      '張客服',     'pbkdf2-sha256$100000$f4LzRBYNcVvvhwG+QPMl3A==$wA0Wl+N4/kZhs95nJnTK61/T8bkw1tV7kMYR3Q8aW2w='),
  (6, 'manager@example.com',    '李主管',     'pbkdf2-sha256$100000$Y+jCpavm7BCtsrR7kaCNBw==$7kt9m72yBL9FGHm6d0yOYCO39+RXf+UlEGfFQGwKKAM='),
  (7, 'accountant@example.com', '吳會計',     'pbkdf2-sha256$100000$8u/5lfFsWQae4dNObpRTGA==$ckaZaSg7xXFjpv4qgnJyVpgvsP/FKgwEgveqbyRGUrA=');

INSERT INTO roles (id, code, name, permissions) VALUES
  (1, 'admin',      '系統管理員', '{"settings.edit": true, "docs.edit": false}'),
  (2, 'purchaser',  '採購',       '{"po.create": true, "po.approve": false, "substitute.create": true}'),
  (3, 'warehouse',  '倉管',       '{"stock.scan": true, "stock.view_cost": false, "stock.adjust": false}'),
  (4, 'qc',         '品檢',       '{"inspection.judge": true, "lot.freeze": true}'),
  (5, 'sales',      '客服與業務', '{"so.create": true, "return.create": true, "stock.view_cost": false}'),
  (6, 'manager',    '主管',       '{"po.approve": true, "count.approve": true, "doc.void": true}'),
  (7, 'accountant', '會計',       '{"account.edit": true, "stock.view_cost": true}');

INSERT INTO user_roles (user_id, role_id) VALUES (1,1),(2,2),(3,3),(4,4),(5,5),(6,6),(7,7);

-- ---------------------------------------------------------------------
-- 單位
-- ---------------------------------------------------------------------
INSERT INTO uoms (id, code, name, decimals) VALUES
  (1, 'PCS',  '顆', 0),
  (2, 'REEL', '捲', 0),
  (3, 'EA',   '件', 0),
  (4, 'UNIT', '個', 0),
  (5, 'CTN',  '盒', 0),
  (6, 'BOX',  '箱', 0);

-- ---------------------------------------------------------------------
-- 產業設定：五個模板，現在用的是半導體零件
-- ---------------------------------------------------------------------
INSERT INTO industry_profile
  (id, template_code, is_active, terms, track_date_kind, track_date_format, pick_order,
   customer_date_rule, storage_tags, inspection_checklist, pack_checklist, rules, plugins)
VALUES
  (1, 'semiconductor', true,
   '{"item":"料號","lot":"捲","base_uom":"顆"}', 'date_code', 'YYWW', 'oldest_first',
   'max_age_months', '["dry"]', '["label","appearance","vacuum","humidity_card"]',
   '[{"when":{"extra.msl":["2","3","4","5"]},"checks":["desiccant","humidity_card","vacuum_seal"]}]',
   '{"msl_floor_life_hours":{"2":8760,"3":168,"4":72,"5":48}}',
   '{lot_date_tracking,ecommerce_sync,incoming_inspection}'),
  (2, 'ecommerce', false,
   '{"item":"品號","lot":"批","base_uom":"件"}', 'receive_week', NULL, 'oldest_first',
   NULL, '["battery"]', NULL,
   '[{"when":{"extra.has_battery":[true]},"checks":["battery_separate","battery_label"]}]',
   '{}', '{ecommerce_sync}'),
  (3, 'apparel', false,
   '{"item":"款號","lot":"批","base_uom":"件"}', 'season', NULL, 'oldest_first',
   NULL, '["hanging"]', NULL, NULL, '{}', '{variant_matrix,ecommerce_sync}'),
  (4, 'beauty', false,
   '{"item":"品號","lot":"批","base_uom":"個"}', 'expiry', 'YYYY-MM-DD', 'expiry_first',
   'min_remaining_days', '["temp_control"]', '["label","seal"]', NULL, '{}', '{lot_date_tracking}'),
  (5, 'hardware', false,
   '{"item":"品號","lot":"批","base_uom":"個"}', 'receive_week', NULL, 'oldest_first',
   NULL, '["hazmat","battery"]', NULL, NULL, '{}', '{multi_uom}');

INSERT INTO attribute_defs (entity, key, label, data_type, options, is_required, is_variant_axis, sort_order) VALUES
  ('item', 'msl',         '濕敏等級',     'select',  '["1","2","3","4","5"]', false, false, 10),
  ('item', 'package',     '封裝',         'text',    NULL,                    false, false, 20),
  ('item', 'has_battery', '含鋰電池',     'boolean', NULL,                    false, false, 30),
  ('item', 'size',        '尺寸',         'select',  '["S","M","L","XL"]',    false, true,  40),
  ('item', 'color',       '顏色',         'select',  '["黑","白","灰"]',      false, true,  50),
  ('item', 'season',      '季別',         'text',    NULL,                    false, false, 60),
  ('item', 'is_hazmat',   '危險品',       'boolean', NULL,                    false, false, 70),
  ('lot',  'reel_qty',    '一捲原本幾顆', 'number',  NULL,                    false, false, 10),
  ('lot',  'mfg_date',    '製造日期',     'date',    NULL,                    false, false, 20);

-- ---------------------------------------------------------------------
-- 倉庫與儲位
-- ---------------------------------------------------------------------
INSERT INTO warehouses (id, code, name) VALUES (1, 'WH1', '新北總倉');

INSERT INTO locations (id, warehouse_id, parent_id, code, zone_type, storage_tags, is_pickable) VALUES
  (1,  1, NULL, 'RCV',     'receiving',  '{}',             false),
  (2,  1, NULL, 'QC',      'inspection', '{}',             false),
  (3,  1, NULL, 'QRT',     'quarantine', '{}',             false),
  (4,  1, NULL, 'SHIP',    'shipping',   '{}',             false),
  (10, 1, NULL, 'A',       'storage',    '{dry}',          false),
  (11, 1, 10,   'A-01-01', 'storage',    '{dry}',          true),
  (12, 1, 10,   'A-01-02', 'storage',    '{dry}',          true),
  (13, 1, NULL, 'B-01-01', 'storage',    '{}',             true),
  (14, 1, NULL, 'B-01-02', 'storage',    '{battery}',      true),
  (15, 1, NULL, 'C-01-01', 'storage',    '{hanging}',      true),
  (16, 1, NULL, 'D-01-01', 'storage',    '{temp_control}', true),
  (17, 1, NULL, 'E-01-01', 'storage',    '{hazmat}',       true);

-- ---------------------------------------------------------------------
-- 客戶與供應商（虛構）
-- ---------------------------------------------------------------------
INSERT INTO partners (id, code, name, is_customer, is_supplier, source_type, payment_terms_days, credit_limit, date_requirement) VALUES
  (501, 'C-0001', '星河電子',       true,  false, NULL,          30, 200000, '{"max_age_months":24}'),
  (502, 'C-0002', '網路零售客',     true,  false, NULL,          0,  NULL,   NULL),
  (503, 'C-0003', '晨光美容工作室', true,  false, NULL,          30, 50000,  '{"min_remaining_days":180}'),
  (504, 'C-0004', '大同五金行',     true,  false, NULL,          30, 80000,  NULL),
  (601, 'S-0001', '藍海半導體',     false, true,  'maker',       30, NULL,   NULL),
  (602, 'S-0002', '恆通電子代理',   false, true,  'distributor', 30, NULL,   NULL),
  (603, 'S-0003', '速達現貨',       false, true,  'broker',      0,  NULL,   NULL),
  (604, 'S-0004', '凱文 3C 批發',   false, true,  NULL,          30, NULL,   NULL),
  (605, 'S-0005', '織里成衣',       false, true,  NULL,          30, NULL,   NULL),
  (606, 'S-0006', '花漾生技',       false, true,  NULL,          30, NULL,   NULL),
  (607, 'S-0007', '鋼鐵人工具',     false, true,  NULL,          30, NULL,   NULL);

INSERT INTO sales_channels (id, code, name, kind) VALUES
  (1, 'WEB',    '自家網站', 'web'),
  (2, 'MKT',    '電商平台', 'marketplace'),
  (3, 'MANUAL', '人工建單', 'manual');

-- ---------------------------------------------------------------------
-- 品項
-- ---------------------------------------------------------------------
INSERT INTO items (id, code, name, spec, parent_item_id, variant_key, base_uom_id, tracking_mode, lot_input,
                   std_pack_qty, min_qty, max_qty, storage_tag, unit_weight_g, avg_cost, extra) VALUES
  -- 半導體零件
  (1101, 'STM32F103C8T6', '32 位元微控制器', 'LQFP48', NULL, NULL, 1, 'lot', 'scan', 2500, 500, 7500, 'dry', 0.21, 36.0, '{"msl":"3","package":"LQFP48"}'),
  (1102, 'GRM188R71H104', '積層陶瓷電容 0.1uF', '0603', NULL, NULL, 1, 'lot', 'scan', 4000, 20000, 40000, NULL, 0.006, 0.5, '{"msl":"1","package":"0603"}'),
  (1103, 'GD32F103C8T6', '32 位元微控制器（替代）', 'LQFP48', NULL, NULL, 1, 'lot', 'scan', 2500, NULL, NULL, 'dry', 0.21, NULL, '{"msl":"3","package":"LQFP48"}'),
  -- 一般電商
  (1201, 'PB-10000', '行動電源 10000mAh', NULL, NULL, NULL, 3, 'lot', 'auto', NULL, 20, 100, 'battery', NULL, 300, '{"has_battery":true}'),
  (1202, 'CASE-15',  '手機殼 15 系列',     NULL, NULL, NULL, 3, 'lot', 'auto', NULL, 30, 150, NULL, NULL, 50, '{"has_battery":false}'),
  -- 服飾零售
  (1301, 'TS-CLASSIC',     '經典圓領 T 恤', NULL, NULL, NULL, 3, 'lot', 'auto', NULL, NULL, NULL, 'hanging', NULL, NULL, '{}'),
  (1302, 'TS-CLASSIC-M-BK','經典圓領 T 恤 M 黑', NULL, 1301, 'M/黑', 3, 'lot', 'auto', NULL, 10, 50, 'hanging', NULL, 150, '{"size":"M","color":"黑","season":"2026SS"}'),
  (1303, 'TS-CLASSIC-L-WH','經典圓領 T 恤 L 白', NULL, 1301, 'L/白', 3, 'lot', 'auto', NULL, 10, 50, 'hanging', NULL, 150, '{"size":"L","color":"白","season":"2025FW"}'),
  -- 美妝保養
  (1401, 'SERUM-30', '保濕精華 30ml', NULL, NULL, NULL, 4, 'lot', 'scan', NULL, 20, 120, 'temp_control', NULL, 200, '{}'),
  -- 五金工具
  (1501, 'SCREW-M4', '不鏽鋼螺絲 M4x10', NULL, NULL, NULL, 4, 'lot', 'auto', 120, 100, 600, NULL, 1.2, 0.3, '{"is_hazmat":false}'),
  (1502, 'DRILL-18V', '18V 充電電鑽', NULL, NULL, NULL, 4, 'serial', 'scan', NULL, 2, 10, 'battery', NULL, 1500, '{"has_battery":true}');

INSERT INTO item_uom_conversions (item_id, uom_id, factor) VALUES
  (1101, 2, 2500),
  (1102, 2, 4000),
  (1103, 2, 2500),
  (1501, 5, 10),
  (1501, 6, 120);

INSERT INTO item_substitutes (item_id, substitute_item_id, difference_note, is_two_way, created_by) VALUES
  (1101, 1103, '腳位相容，最高時脈與部分周邊暫存器不同，需客戶確認韌體', false, 2);

INSERT INTO supplier_items (supplier_id, item_id, supplier_item_code, lead_time_days, moq, last_price, is_preferred) VALUES
  (601, 1101, 'BS-F103C8', 56, 2500, 38.5, true),
  (603, 1101, NULL,         3,  NULL, 30,   false),
  (602, 1102, 'HT-104-0603', 14, 4000, 0.5, true),
  (604, 1201, NULL, 7, 10, 300, true),
  (604, 1202, NULL, 7, 50, 50,  true),
  (605, 1302, NULL, 30, 30, 150, true),
  (605, 1303, NULL, 30, 30, 150, true),
  (606, 1401, NULL, 21, 60, 200, true),
  (607, 1501, NULL, 5, 120, 0.3, true),
  (607, 1502, NULL, 10, 1, 1500, true);

INSERT INTO label_parse_rules (name, supplier_id, match_pattern, field_map, priority) VALUES
  ('藍海半導體 2D 標籤', 601, '^\[\)>.*', '{"item":"1P","qty":"Q","date":"9D","lot":"1T"}', 10);

-- ---------------------------------------------------------------------
-- 採購單（PO8 還沒到貨，算在途量）
-- ---------------------------------------------------------------------
INSERT INTO purchase_orders (id, code, status, doc_date, supplier_id, expected_date, total_amount, created_by) VALUES
  (1, 'PO-20261001-001', 'received', '2026-10-01', 601, '2026-10-05', 192500, 2),
  (2, 'PO-20261002-001', 'received', '2026-10-02', 603, '2026-10-05', 75000,  2),
  (3, 'PO-20261002-002', 'received', '2026-10-02', 602, '2026-10-06', 2000,   2),
  (4, 'PO-20261003-001', 'received', '2026-10-03', 604, '2026-10-07', 20000,  2),
  (5, 'PO-20261003-002', 'received', '2026-10-03', 605, '2026-10-08', 9000,   2),
  (6, 'PO-20261003-003', 'received', '2026-10-03', 606, '2026-10-08', 12000,  2),
  (7, 'PO-20261004-001', 'received', '2026-10-04', 607, '2026-10-08', 5220,   2),
  (8, 'PO-20261215-001', 'approved', '2026-12-15', 602, '2026-12-29', 2000,   2),
  -- PO9：向現貨商補 1 捲 MCU，到貨會進待檢區（示範檢驗判定用）
  (9, 'PO-20261215-002', 'approved', '2026-12-15', 603, '2026-12-29', 75000,  2),
  -- PO10：同樣向現貨商買，示範「判要烘烤 → 烘完重驗」
  (10, 'PO-20261215-003', 'approved', '2026-12-15', 603, '2026-12-29', 75000, 2);

INSERT INTO purchase_order_lines (id, po_id, line_no, item_id, uom_id, qty, qty_base, unit_price, qty_received_base) VALUES
  (1,  1, 1, 1101, 2, 2,   5000, 96250, 5000),
  (2,  2, 1, 1101, 2, 1,   2500, 75000, 2500),
  (3,  3, 1, 1102, 2, 1,   4000, 2000,  4000),
  (4,  4, 1, 1201, 3, 50,  50,   300,   50),
  (5,  4, 2, 1202, 3, 100, 100,  50,    100),
  (6,  5, 1, 1302, 3, 30,  30,   150,   30),
  (7,  5, 2, 1303, 3, 30,  30,   150,   30),
  (8,  6, 1, 1401, 4, 60,  60,   200,   60),
  (9,  7, 1, 1501, 6, 2,   240,  360,   240),
  (10, 7, 2, 1502, 4, 3,   3,    1500,  3),
  (11, 8, 1, 1102, 2, 1,   4000, 2000,  0),
  (12, 9, 1, 1101, 2, 1,   2500, 75000, 0),
  (13, 10, 1, 1101, 2, 1,  2500, 75000, 0);

INSERT INTO approvals (doc_type, doc_id, requested_by, approver_id, status, decided_at) VALUES
  ('purchase_order', 1, 2, 6, 'approved', '2026-10-01 15:00+08'),
  ('purchase_order', 2, 2, 6, 'approved', '2026-10-02 15:00+08');

-- ---------------------------------------------------------------------
-- 收貨：先建批，再建收貨明細，再把批指回收貨明細
-- ---------------------------------------------------------------------
INSERT INTO receipts (id, code, status, doc_date, po_id, warehouse_id, flow_mode, created_by) VALUES
  (1, 'RC-20261005-001', 'done', '2026-10-05', 1, 1, 'direct',  3),
  (2, 'RC-20261005-002', 'done', '2026-10-05', 2, 1, 'inspect', 3),
  (3, 'RC-20261006-001', 'done', '2026-10-06', 3, 1, 'direct',  3),
  (4, 'RC-20261007-001', 'done', '2026-10-07', 4, 1, 'direct',  3),
  (5, 'RC-20261008-001', 'done', '2026-10-08', 5, 1, 'direct',  3),
  (6, 'RC-20261008-002', 'done', '2026-10-08', 6, 1, 'direct',  3),
  (7, 'RC-20261008-003', 'done', '2026-10-08', 7, 1, 'direct',  3);

INSERT INTO lots (id, code, item_id, supplier_lot_no, serial_no, track_date_label, track_date, supplier_id, status, extra) VALUES
  -- 半導體：Date Code 原樣存，換算成日期
  (1,  'R-0101', 1101, '4A2213', NULL, '2445', '2024-11-04', 601, 'available', '{"reel_qty":2500}'),
  (2,  'R-0102', 1101, '5B0811', NULL, '2532', '2025-08-04', 601, 'available', '{"reel_qty":2500}'),
  (3,  'R-0103', 1101, 'BRK-77', NULL, '2410', '2024-03-04', 603, 'pending_inspection', '{"reel_qty":2500}'),
  (4,  'R-0104', 1102, 'M2540A', NULL, '2540', '2025-09-29', 602, 'available', '{"reel_qty":4000}'),
  -- 一般電商：系統自動建批，日期是進貨週
  (5,  'L-1201-2641', 1201, NULL, NULL, '2026-W41', '2026-10-05', 604, 'available', '{}'),
  (6,  'L-1202-2641', 1202, NULL, NULL, '2026-W41', '2026-10-05', 604, 'available', '{}'),
  -- 服飾：日期是季別
  (7,  'L-1302-26SS', 1302, NULL, NULL, '2026SS', '2026-03-01', 605, 'available', '{}'),
  (8,  'L-1303-25FW', 1303, NULL, NULL, '2025FW', '2025-09-01', 605, 'available', '{}'),
  -- 美妝：日期是效期
  (9,  'B-1401-A', 1401, 'SER2406', NULL, '2028-06-30', '2028-06-30', 606, 'available', '{"mfg_date":"2026-06-30"}'),
  -- 五金：螺絲自動建批；電鑽一台一個序號
  (10, 'L-1501-2641', 1501, NULL, NULL, '2026-W41', '2026-10-05', 607, 'available', '{}'),
  (11, 'S-DR-0001', 1502, NULL, 'DR18-0001', '2026-W41', '2026-10-05', 607, 'available', '{}'),
  (12, 'S-DR-0002', 1502, NULL, 'DR18-0002', '2026-W41', '2026-10-05', 607, 'available', '{}'),
  (13, 'S-DR-0003', 1502, NULL, 'DR18-0003', '2026-W41', '2026-10-05', 607, 'available', '{}');

INSERT INTO receipt_lines (id, receipt_id, line_no, item_id, uom_id, qty, qty_base, po_line_id, lot_id,
                           received_location_id, putaway_location_id, putaway_at, putaway_by, needs_inspection) VALUES
  (1,  1, 1, 1101, 2, 1,  2500, 1,  1,  1, 12,   '2026-10-05 11:00+08', 3, false),
  (2,  1, 2, 1101, 2, 1,  2500, 1,  2,  1, 11,   '2026-10-05 11:05+08', 3, false),
  (3,  2, 1, 1101, 2, 1,  2500, 2,  3,  2, NULL, NULL,                  NULL, true),
  (4,  3, 1, 1102, 2, 1,  4000, 3,  4,  1, 12,   '2026-10-06 10:00+08', 3, false),
  (5,  4, 1, 1201, 3, 50, 50,   4,  5,  1, 14,   '2026-10-07 10:00+08', 3, false),
  (6,  4, 2, 1202, 3, 100,100,  5,  6,  1, 13,   '2026-10-07 10:05+08', 3, false),
  (7,  5, 1, 1302, 3, 30, 30,   6,  7,  1, 15,   '2026-10-08 10:00+08', 3, false),
  (8,  5, 2, 1303, 3, 30, 30,   7,  8,  1, 15,   '2026-10-08 10:05+08', 3, false),
  (9,  6, 1, 1401, 4, 60, 60,   8,  9,  1, 16,   '2026-10-08 11:00+08', 3, false),
  (10, 7, 1, 1501, 6, 2,  240,  9,  10, 1, 13,   '2026-10-08 14:00+08', 3, false),
  (11, 7, 2, 1502, 4, 1,  1,    10, 11, 1, 14,   '2026-10-08 14:05+08', 3, false),
  (12, 7, 3, 1502, 4, 1,  1,    10, 12, 1, 14,   '2026-10-08 14:05+08', 3, false),
  (13, 7, 4, 1502, 4, 1,  1,    10, 13, 1, 14,   '2026-10-08 14:05+08', 3, false);

UPDATE lots SET receipt_line_id = id WHERE id BETWEEN 1 AND 13;   -- 範例裡批和收貨明細剛好同號

-- 收貨與上架的流水（餘額由觸發器自動更新）
INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         unit_cost, doc_type, doc_id, doc_line_id, user_id)
SELECT (r.doc_date + time '09:00') AT TIME ZONE 'Asia/Taipei', 'receive', rl.item_id, rl.lot_id, NULL, rl.received_location_id, rl.qty_base,
       pl.unit_price * rl.qty / rl.qty_base, 'receipt', rl.receipt_id, rl.id, 3
FROM receipt_lines rl
JOIN receipts r ON r.id = rl.receipt_id
JOIN purchase_order_lines pl ON pl.id = rl.po_line_id
ORDER BY rl.id;

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         doc_type, doc_id, doc_line_id, user_id)
SELECT rl.putaway_at, 'putaway', rl.item_id, rl.lot_id, rl.received_location_id, rl.putaway_location_id, rl.qty_base,
       'receipt', rl.receipt_id, rl.id, 3
FROM receipt_lines rl
WHERE rl.putaway_location_id IS NOT NULL
ORDER BY rl.id;

-- 每次收貨產生應付
INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, status, created_by)
SELECT 'payable', po.supplier_id, 'receipt', r.id, po.total_amount,
       r.doc_date + p.payment_terms_days, CASE WHEN r.id <= 2 THEN 'settled' ELSE 'open' END, 7
FROM receipts r
JOIN purchase_orders po ON po.id = r.po_id
JOIN partners p ON p.id = po.supplier_id;

-- 現貨商的貨要檢驗：判定不合格 → 搬到隔離區、批改隔離、開退給供應商的退貨單草稿
INSERT INTO inspections (id, receipt_line_id, lot_id, status, checklist, result, reason, qty_passed_base, qty_failed_base,
                         inspector_id, inspected_at, created_by) VALUES
  (1, 3, 3, 'done', '{"label":false,"appearance":true,"vacuum":true,"humidity_card":true}', 'fail',
   '標籤印刷與原廠不符，疑似仿冒', 0, 2500, 4, '2026-10-06 09:30+08', 3);
INSERT INTO approvals (doc_type, doc_id, requested_by, approver_id, status, decided_at, comment) VALUES
  ('inspection', 1, 4, 6, 'approved', '2026-10-06 09:35+08', '同意隔離並退回供應商');

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         doc_type, doc_id, user_id, note)
VALUES ('2026-10-06 09:40+08', 'quarantine', 1101, 3, 2, 3, 2500, 'inspection', 1, 4, '標籤印刷與原廠不符，疑似仿冒');

UPDATE lots SET status = 'quarantined' WHERE id = 3;
INSERT INTO lot_events (lot_id, event_type, from_status, to_status, doc_type, doc_id, note, user_id, occurred_at) VALUES
  (3, 'status_changed', 'pending_inspection', 'quarantined', 'inspection', 1, '進料檢驗不合格', 4, '2026-10-06 09:40+08');

INSERT INTO returns (id, code, status, doc_date, direction, partner_id, receipt_id, reason_code, created_by) VALUES
  (2, 'RT-20261006-001', 'requested', '2026-10-06', 'out', 603, 2, 'quality', 4);
INSERT INTO return_lines (return_id, line_no, item_id, uom_id, qty, qty_base, lot_id, receipt_line_id) VALUES
  (2, 1, 1101, 2, 1, 2500, 3, 3);

-- 半導體：R-0101 拆封檢查過，正在空氣中計時（查詢 8 會找到它）
UPDATE lots SET opened_at = now() - interval '166 hours',
                exposure_deadline = now() + interval '2 hours'
 WHERE id = 1;
INSERT INTO lot_events (lot_id, event_type, note, user_id, occurred_at) VALUES
  (1, 'opened', '抽樣量測拆封', 4, now() - interval '166 hours');

-- 調撥：電容從 A-01-02 搬 1,000 顆到 A-01-01
INSERT INTO transfers (id, code, status, doc_date, from_warehouse_id, to_warehouse_id, created_by) VALUES
  (1, 'TF-20261010-001', 'done', '2026-10-10', 1, 1, 3);
INSERT INTO transfer_lines (id, transfer_id, line_no, item_id, uom_id, qty, qty_base, lot_id, from_location_id, to_location_id) VALUES
  (1, 1, 1, 1102, 1, 1000, 1000, 4, 12, 11);
INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         doc_type, doc_id, doc_line_id, user_id)
VALUES ('2026-10-10 15:00+08', 'transfer', 1102, 4, 12, 11, 1000, 'transfer', 1, 1, 3);

-- ---------------------------------------------------------------------
-- 銷售訂單
-- ---------------------------------------------------------------------
INSERT INTO sales_orders (id, code, status, doc_date, customer_id, channel_id, external_order_no,
                          ship_to_name, ship_to_phone, ship_to_address, ship_to_store_code, shipping_method,
                          total_amount, created_by) VALUES
  (1, 'SO-20261101-001', 'shipped',  '2026-11-01', 501, 1, 'W-1001',   '星河電子 採購部', '02-2222-0000', '新北市（範例地址）', NULL,     'courier',       18000, 5),
  (2, 'SO-20261105-001', 'shipped',  '2026-11-05', 502, 2, 'MK-88001', '陳小姐',          '0900-000-001', NULL,                 '201234', 'store_pickup',  988,   5),
  (3, 'SO-20261106-001', 'shipped',  '2026-11-06', 502, 1, 'W-1002',   '林先生',          '0900-000-002', '台中市（範例地址）', NULL,     'home_delivery', 390,   5),
  (4, 'SO-20261110-001', 'reserved', '2026-11-10', 502, 1, 'W-1003',   '林先生',          '0900-000-002', '台中市（範例地址）', NULL,     'home_delivery', 390,   5),
  (5, 'SO-20261112-001', 'shipped',  '2026-11-12', 503, 1, 'W-1004',   '晨光美容工作室',  '04-2333-0000', '台中市（範例地址）', NULL,     'home_delivery', 3250,  5),
  (6, 'SO-20261115-001', 'shipped',  '2026-11-15', 504, 3, NULL,       '大同五金行',      '07-3444-0000', '高雄市（範例地址）', NULL,     'courier',       2590,  5),
  (7, 'SO-20261218-001', 'reserved', '2026-12-18', 501, 1, 'W-1005',   '星河電子 採購部', '02-2222-0000', '新北市（範例地址）', NULL,     'courier',       30000, 5);

INSERT INTO sales_order_lines (id, so_id, line_no, item_id, uom_id, qty, qty_base, unit_price, qty_shipped_base) VALUES
  (1, 1, 1, 1101, 1, 300, 300, 60,   300),
  (2, 2, 1, 1201, 3, 1,   1,   590,  1),
  (3, 2, 2, 1202, 3, 2,   2,   199,  2),
  (4, 3, 1, 1303, 3, 1,   1,   390,  1),
  (5, 4, 1, 1302, 3, 1,   1,   390,  0),
  (6, 5, 1, 1401, 4, 5,   5,   650,  5),
  (7, 6, 1, 1501, 5, 2,   20,  50,   20),
  (8, 6, 2, 1502, 4, 1,   1,   2490, 1),
  (9, 7, 1, 1101, 1, 500, 500, 60,   0);

-- 預留：挑最舊、符合客戶要求的批（星河電子要 Date Code 兩年內，所以 R-0101 不能用，挑 R-0102）
INSERT INTO reservations (id, so_line_id, item_id, lot_id, location_id, qty_base, created_by) VALUES
  (1, 1, 1101, 2,  11, 300, 5),
  (2, 2, 1201, 5,  14, 1,   5),
  (3, 3, 1202, 6,  13, 2,   5),
  (4, 4, 1303, 8,  15, 1,   5),   -- 服飾：舊季 2025FW 先出
  (5, 5, 1302, 7,  15, 1,   5),
  (6, 6, 1401, 9,  16, 5,   5),   -- 美妝：效期 2028-06-30，剩餘超過 180 天
  (7, 7, 1501, 10, 13, 20,  5),
  (8, 8, 1502, 11, 14, 1,   5),
  (9, 9, 1101, 2,  11, 500, 5);

-- 半導體拆零：從 R-0102 拆 300 顆出來，產生子批 R-0102-1
INSERT INTO lots (id, code, item_id, parent_lot_id, supplier_lot_no, track_date_label, track_date, supplier_id,
                  status, is_split, opened_at, exposure_deadline, extra)
VALUES (14, 'R-0102-1', 1101, 2, '5B0811', '2532', '2025-08-04', 601, 'available', true,
        '2026-11-01 10:00+08', '2026-11-08 10:00+08', '{}');
INSERT INTO lot_events (lot_id, event_type, doc_type, doc_id, note, user_id, occurred_at) VALUES
  (14, 'opened', 'shipment', 1, '揀貨拆零', 3, '2026-11-01 10:00+08');

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base, doc_type, doc_id, user_id) VALUES
  ('2026-11-01 10:00+08', 'split_out', 1101, 2,  11, NULL, 300, 'shipment', 1, 3),
  ('2026-11-01 10:00+08', 'split_in',  1101, 14, NULL, 11, 300, 'shipment', 1, 3);

-- 出貨單（揀貨完先把預留改成已揀，再寫出貨流水）
INSERT INTO shipments (id, code, status, doc_date, so_id, warehouse_id, carrier, tracking_no, package_no, pack_checks, shipped_at, created_by) VALUES
  (1, 'SH-20261101-001', 'shipped', '2026-11-01', 1, 1, '宅配通', 'T000000001', 1, '{"desiccant":true,"humidity_card":true,"vacuum_seal":true}', '2026-11-01 16:00+08', 3),
  (2, 'SH-20261105-001', 'shipped', '2026-11-05', 2, 1, '超商物流', 'S000000001', 1, '{"battery_separate":true,"battery_label":true}', '2026-11-05 16:00+08', 3),
  (3, 'SH-20261106-001', 'shipped', '2026-11-06', 3, 1, '宅配通', 'T000000002', 1, '{}', '2026-11-06 16:00+08', 3),
  (4, 'SH-20261112-001', 'shipped', '2026-11-12', 5, 1, '宅配通', 'T000000003', 1, '{}', '2026-11-12 16:00+08', 3),
  (5, 'SH-20261115-001', 'shipped', '2026-11-15', 6, 1, '貨運',   'F000000001', 1, '{}', '2026-11-15 16:00+08', 3);

UPDATE reservations SET status = 'picked' WHERE id IN (1, 2, 3, 4, 6, 7, 8);

INSERT INTO shipment_lines (id, shipment_id, line_no, item_id, uom_id, qty, qty_base, so_line_id, reservation_id, lot_id, from_location_id, is_split) VALUES
  (1, 1, 1, 1101, 1, 300, 300, 1, 1, 14, 11, true),
  (2, 2, 1, 1201, 3, 1,   1,   2, 2, 5,  14, false),
  (3, 2, 2, 1202, 3, 2,   2,   3, 3, 6,  13, false),
  (4, 3, 1, 1303, 3, 1,   1,   4, 4, 8,  15, false),
  (5, 4, 1, 1401, 4, 5,   5,   6, 6, 9,  16, false),
  (6, 5, 1, 1501, 5, 2,   20,  7, 7, 10, 13, false),
  (7, 5, 2, 1502, 4, 1,   1,   8, 8, 11, 14, false);

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         doc_type, doc_id, doc_line_id, user_id)
SELECT s.shipped_at, 'ship', sl.item_id, sl.lot_id, sl.from_location_id, NULL, sl.qty_base,
       'shipment', s.id, sl.id, 3
FROM shipment_lines sl JOIN shipments s ON s.id = sl.shipment_id
ORDER BY sl.id;

UPDATE lots SET status = 'depleted' WHERE id IN (14, 11);

-- 出貨產生應收（星河電子那筆 2026-12-01 到期，還沒收，查詢 9 會找到）
INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, status, created_by)
SELECT 'receivable', so.customer_id, 'shipment', s.id, so.total_amount,
       s.doc_date + p.payment_terms_days,
       CASE WHEN p.payment_terms_days = 0 THEN 'settled' ELSE 'open' END, 7
FROM shipments s
JOIN sales_orders so ON so.id = s.so_id
JOIN partners p ON p.id = so.customer_id;

-- ---------------------------------------------------------------------
-- 服飾換貨：L 白退回、可再賣，另開 M 黑的新訂單（SO4）
-- ---------------------------------------------------------------------
INSERT INTO returns (id, code, status, doc_date, direction, partner_id, shipment_id, reason_code, exchange_so_id, created_by) VALUES
  (1, 'RMA-20261110-001', 'closed', '2026-11-10', 'in', 502, 3, 'wrong_order', 4, 5);
INSERT INTO return_lines (id, return_id, line_no, item_id, uom_id, qty, qty_base, qty_done_base, lot_id, shipment_line_id, disposition, to_location_id) VALUES
  (2, 1, 1, 1303, 3, 1, 1, 1, 8, 4, 'restock', 15);
-- 先前那筆退給供應商的明細 id 是 1，這裡從 2 開始

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base, doc_type, doc_id, doc_line_id, user_id) VALUES
  ('2026-11-10 11:00+08', 'return_in', 1303, 8, NULL, 1,  1, 'return', 1, 2, 3),
  ('2026-11-10 11:30+08', 'putaway',   1303, 8, 1,    15, 1, 'return', 1, 2, 3);

INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, status, created_by) VALUES
  ('receivable', 502, 'return', 1, -390, '2026-11-10', 'settled', 7);

-- ---------------------------------------------------------------------
-- 盤點：B-01-01 盤到手機殼少 1 件，複盤確認後主管簽核調整
-- ---------------------------------------------------------------------
INSERT INTO stock_counts (id, code, status, doc_date, warehouse_id, scope, variance_amount, created_by) VALUES
  (1, 'SC-20261130-001', 'adjusted', '2026-11-30', 1, '{"location_ids":[13]}', -50, 6);

INSERT INTO stock_count_lines (count_id, line_no, item_id, uom_id, location_id, lot_id, qty_book_base, qty_counted_base, qty_recount_base, counted_by, recounted_by) VALUES
  (1, 1, 1202, 3, 13, 6,  98,  97,  97,  3, 4),
  (1, 2, 1501, 4, 13, 10, 220, 220, NULL, 3, NULL);

INSERT INTO approvals (doc_type, doc_id, requested_by, approver_id, status, decided_at) VALUES
  ('stock_count', 1, 3, 6, 'approved', '2026-11-30 17:00+08');

INSERT INTO stock_moves (moved_at, move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                         unit_cost, doc_type, doc_id, doc_line_id, user_id, note)
VALUES ('2026-11-30 17:05+08', 'count_adjust', 1202, 6, 13, NULL, 1, 50, 'stock_count', 1, 1, 6, '盤虧 1 件');

-- ---------------------------------------------------------------------
-- 條碼：每一批、每一格都有內部條碼；R-0101 另外綁原廠條碼
-- ---------------------------------------------------------------------
INSERT INTO barcodes (code, source, target_type, target_id, format)
SELECT 'PP:LOT:' || id, 'internal', 'lot', id, 'qr' FROM lots;
INSERT INTO barcodes (code, source, target_type, target_id, format)
SELECT 'PP:LOC:' || code, 'internal', 'location', id, 'code128' FROM locations;
INSERT INTO barcodes (code, source, target_type, target_id, format) VALUES
  ('[)>06P STM32F103C8T6 Q2500 9D2445 1T4A2213', 'external', 'lot', 1, 'datamatrix');

-- ---------------------------------------------------------------------
-- 通知、操作紀錄、單號
-- ---------------------------------------------------------------------
INSERT INTO notifications (user_id, kind, title, doc_type, doc_id) VALUES
  (3, 'exposure', 'R-0101 拆封快到期，請放回防潮櫃或送烘烤', NULL, NULL),
  (2, 'shortage', 'GRM188R71H104 低於最低庫存，已列入建議採購', NULL, NULL),
  (7, 'overdue',  '星河電子 SO-20261101-001 應收已逾期', 'sales_order', 1);

INSERT INTO audit_logs (occurred_at, user_id, action, table_name, record_id, before, after) VALUES
  ('2026-10-01 15:00+08', 6, 'approve', 'purchase_orders', 1, '{"status":"pending_approval"}', '{"status":"approved"}'),
  ('2026-10-06 09:40+08', 4, 'update',  'lots',            3, '{"status":"pending_inspection"}', '{"status":"quarantined"}'),
  ('2026-11-30 17:00+08', 6, 'approve', 'stock_counts',    1, '{"status":"pending_approval"}', '{"status":"adjusted"}');

INSERT INTO doc_sequences (doc_type, prefix, period, last_no) VALUES
  ('purchase_order', 'PO', '20261001', 1), ('purchase_order', 'PO', '20261002', 2),
  ('purchase_order', 'PO', '20261003', 3), ('purchase_order', 'PO', '20261004', 1),
  ('purchase_order', 'PO', '20261215', 3),
  ('receipt', 'RC', '20261005', 2), ('receipt', 'RC', '20261006', 1),
  ('receipt', 'RC', '20261007', 1), ('receipt', 'RC', '20261008', 3),
  ('sales_order', 'SO', '20261101', 1), ('sales_order', 'SO', '20261105', 1),
  ('sales_order', 'SO', '20261106', 1), ('sales_order', 'SO', '20261110', 1),
  ('sales_order', 'SO', '20261112', 1), ('sales_order', 'SO', '20261115', 1),
  ('sales_order', 'SO', '20261218', 1);

-- ---------------------------------------------------------------------
-- 讓自動編號從目前最大值往後接
-- ---------------------------------------------------------------------
DO $$
DECLARE r record;
BEGIN
  FOR r IN
    SELECT c.table_name
      FROM information_schema.columns c
     WHERE c.table_schema = 'pperp' AND c.column_name = 'id' AND c.is_identity = 'YES'
  LOOP
    EXECUTE format(
      'SELECT setval(pg_get_serial_sequence(%L, ''id''), GREATEST((SELECT COALESCE(MAX(id), 0) FROM %I), 1))',
      'pperp.' || r.table_name, r.table_name);
  END LOOP;
END $$;

COMMIT;
