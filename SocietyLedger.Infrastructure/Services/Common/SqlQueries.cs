namespace SocietyLedger.Infrastructure.Services.Common
{
    /// <summary>
    /// Central location for all raw SQL queries used by DapperService and related services.
    /// </summary>
    public static class SqlQueries
    {
        // ── Saving a payment ───────────────────────────

        /// <summary>
        /// Resolves a flat by its public UUID within the caller's society. FOR UPDATE acquires a row lock to serialise concurrent payment submissions.
        /// </summary>
        public const string LockFlatByPublicId = @"
            SELECT id, public_id, flat_no, society_id
            FROM   flats
            WHERE  public_id  = @FlatPublicId
              AND  society_id = @SocietyId
              AND  is_deleted = FALSE
            FOR UPDATE";

        /// <summary>Same lock as <see cref="LockFlatByPublicId"/>, for many flats.</summary>
        public const string LockFlatsByPublicIds = @"
            SELECT id, public_id, flat_no, society_id
            FROM   flats
            WHERE  public_id  = ANY(@FlatPublicIds)
              AND  society_id = @SocietyId
              AND  is_deleted = FALSE
            ORDER  BY id
            FOR UPDATE";

        /// <summary>
        /// Same lock as <see cref="LockFlatByPublicId"/>, for callers that already have the flat id.
        /// </summary>
        public const string LockFlatById = @"
            SELECT id FROM flats WHERE id = @FlatId AND society_id = @SocietyId FOR UPDATE";

        /// <summary>
        /// Returns all OpeningBalance adjustment rows that still have an outstanding remaining_amount for the given flat, ordered oldest-first (FIFO).
        /// FOR UPDATE prevents concurrent payments from double-allocating the same row.
        /// </summary>
        public const string LockOpeningBalanceAdjustments = @"
            SELECT id,
                   public_id,
                   remaining_amount
            FROM   adjustments
            WHERE  flat_id          = @FlatId
              AND  society_id       = @SocietyId
              AND  entry_type       = @EntryType
              AND  remaining_amount > 0
              AND  is_deleted       = FALSE
            ORDER  BY created_at ASC
            FOR UPDATE";

        /// <summary>
        /// Deducts the allocated amount from an adjustment's remaining_amount. Runs under the same FOR UPDATE lock acquired by LockOpeningBalanceAdjustments.
        /// </summary>
        public const string DeductAdjustmentRemainingAmount = @"
            UPDATE adjustments
            SET    remaining_amount = remaining_amount - @Allocation
            WHERE  id         = @AdjustmentId
              AND  society_id = @SocietyId";

        /// <summary>
        /// Returns all bills with an outstanding balance for the given flat, ordered oldest month first. FOR UPDATE locks each row to prevent concurrent allocations.
        /// </summary>
        public const string LockUnpaidBillsByFlat = @"
            SELECT b.id,
                   b.public_id,
                   b.amount,
                   COALESCE((
                       SELECT SUM(mp.amount)
                       FROM maintenance_payments mp
                       WHERE mp.bill_id = b.id
                         AND mp.is_deleted = FALSE
                         AND mp.reversed_at IS NULL
                         AND LOWER(CAST(mp.category AS text)) = 'maintenance'
                   ), 0) AS paid_amount,
                   b.status_code,
                   b.period
            FROM   bills b
            WHERE  b.flat_id    = @FlatId
              AND  b.society_id = @SocietyId
              AND  b.is_deleted = FALSE
              AND  b.status_code <> 'cancelled'
              AND  b.amount > COALESCE((
                       SELECT SUM(mp.amount)
                       FROM maintenance_payments mp
                       WHERE mp.bill_id = b.id
                         AND mp.is_deleted = FALSE
                         AND mp.reversed_at IS NULL
                         AND LOWER(CAST(mp.category AS text)) = 'maintenance'
                   ), 0)
            ORDER  BY b.period ASC
            FOR UPDATE";

        public const string LockSelectedBillsByPublicIds = @"
            SELECT b.id,
                   b.public_id,
                   b.amount,
                   b.period,
                   b.status_code,
                   COALESCE((
                       SELECT SUM(mp.amount)
                       FROM maintenance_payments mp
                       WHERE mp.bill_id = b.id
                         AND mp.is_deleted = FALSE
                         AND mp.reversed_at IS NULL
                         AND LOWER(CAST(mp.category AS text)) = 'maintenance'
                   ), 0) AS paid_amount
            FROM bills b
            WHERE b.public_id = ANY(@BillPublicIds)
              AND b.flat_id = @FlatId
              AND b.society_id = @SocietyId
              AND b.is_deleted = FALSE
              AND b.status_code <> 'cancelled'
            ORDER BY b.period ASC
            FOR UPDATE";

        public const string LockSelectedOpeningAdjustments = @"
            SELECT a.id, a.public_id, a.remaining_amount
            FROM adjustments a
            WHERE a.public_id = ANY(@AdjustmentPublicIds)
              AND a.flat_id = @FlatId
              AND a.society_id = @SocietyId
              AND a.entry_type = @EntryType
              AND a.is_deleted = FALSE
            FOR UPDATE";

        /// <summary>
        /// Inserts one allocation row into maintenance_payments. Each allocation step (opening balance, bill, or advance) is a separate row sharing the same idempotency_key.
        /// </summary>
        public const string InsertMaintenancePayment = @"
            INSERT INTO maintenance_payments
                (society_id, flat_id, receipt_id, bill_id, adjustment_id, amount, payment_date, payment_mode_id,
                 reference_number, receipt_url, notes, recorded_by, idempotency_key, created_at, category)
            VALUES
                (@SocietyId, @FlatId, @ReceiptId, @BillId, @AdjustmentId, @Amount, @PaymentDate, @PaymentModeId,
                 @ReferenceNumber, @ReceiptUrl, @Notes, @RecordedBy, @IdempotencyKey, @Now,
                 CAST(COALESCE(@Category, 'maintenance') AS payment_category))
            RETURNING id";

        /// <summary>
        /// Loads all allocation rows associated with a given idempotency key. Used to reconstruct the response on duplicate (idempotent) submissions without re-running any write operations.
        /// </summary>
        public const string GetAllocationsByIdempotencyKey = @"
            SELECT mp.id,
                   mp.receipt_id,
                   mp.flat_id,
                   mp.bill_id,
                   b.public_id                  AS bill_public_id,
                   b.period                     AS period,
                   mp.adjustment_id,
                   a.public_id                  AS adjustment_public_id,
                   mp.amount                    AS allocated_amount,
                   mp.notes                     AS notes,
                   mp.outstanding_after_payment AS outstanding_after_payment,
                   mp.category::text            AS category,
                   mp.is_deleted                AS is_deleted
            FROM   maintenance_payments mp
            LEFT JOIN bills       b ON b.id = mp.bill_id
            LEFT JOIN adjustments a ON a.id = mp.adjustment_id
            WHERE  mp.society_id      = @SocietyId
              AND  mp.idempotency_key = @IdempotencyKey
            ORDER  BY mp.id";

        /// <summary>True when this flat already has a payment of the same total on the same day.</summary>
        public const string SamePaymentExists = @"
            SELECT EXISTS (
                SELECT 1
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND flat_id = @FlatId AND category = 'maintenance'
                  AND  is_deleted = FALSE AND reversed_at IS NULL
                  AND  (payment_date AT TIME ZONE 'UTC')::date = CAST(@Date AS date)
                GROUP  BY receipt_id
                HAVING SUM(amount) = @Amount)";

        public const string ReferenceExists = @"
            SELECT EXISTS (
                SELECT 1
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND is_deleted = FALSE AND reversed_at IS NULL
                  AND  LOWER(TRIM(reference_number)) = LOWER(@Reference))";

        /// <summary>
        /// Stamps outstanding_after_payment on every row that shares the same idempotency key.
        /// Executed once after all FIFO allocation inserts, before the transaction commits.
        /// </summary>
        public const string UpdateOutstandingAfterPayment = @"
            UPDATE maintenance_payments
            SET    outstanding_after_payment = @OutstandingAfterPayment
            WHERE  society_id      = @SocietyId
              AND  receipt_id      = @ReceiptId
              AND  is_deleted      = FALSE";

        public const string RecalculateBillPayment = @"
            UPDATE bills b
            SET paid_amount = totals.paid_amount,
                status_code = CASE
                    WHEN b.amount = 0 THEN 'paid'
                    WHEN totals.paid_amount <= 0 THEN 'unpaid'
                    WHEN totals.paid_amount >= b.amount THEN 'paid'
                    ELSE 'partial'
                END,
                updated_at = @Now
            FROM (
                SELECT b2.id,
                       COALESCE(SUM(mp.amount), 0) AS paid_amount
                FROM bills b2
                LEFT JOIN maintenance_payments mp
                  ON mp.bill_id = b2.id
                 AND mp.is_deleted = FALSE
                 AND mp.reversed_at IS NULL
                 AND LOWER(CAST(mp.category AS text)) = 'maintenance'
                WHERE b2.id = @BillId
                GROUP BY b2.id
            ) totals
            WHERE b.id = totals.id";

        public const string ReceiptRows = @"
            SELECT id, bill_id, adjustment_id, amount
            FROM maintenance_payments
            WHERE society_id = @SocietyId
              AND receipt_id = @ReceiptId
              AND is_deleted = FALSE
              AND reversed_at IS NULL
            FOR UPDATE";

        public const string ReverseReceiptRows = @"
            UPDATE maintenance_payments
            SET is_deleted = TRUE,
                deleted_at = @Now,
                reversed_at = @Now,
                reversed_by = @UserId,
                reversal_reason = @Reason
            WHERE society_id = @SocietyId
              AND receipt_id = @ReceiptId
              AND is_deleted = FALSE
              AND reversed_at IS NULL";

        public const string RestoreAdjustment = @"
            UPDATE adjustments
            SET remaining_amount = remaining_amount + @Amount
            WHERE id = @AdjustmentId
              AND society_id = @SocietyId";

        /// <summary>
        /// Uses a flat's advance for a bill: the advance row becomes that bill's payment.
        /// Any amount left over is kept as advance by <see cref="KeepRemainingAdvance"/>.
        /// The idempotency key is dropped only when the same receipt already paid part of this bill,
        /// because ux_maintenance_idempotency allows one row per receipt key and bill.
        /// </summary>
        public const string UseAdvanceForBill = @"
            UPDATE maintenance_payments mp
            SET    bill_id = @BillId,
                   amount  = @Amount,
                   notes   = 'Paid from advance',
                   idempotency_key = CASE WHEN EXISTS (
                       SELECT 1 FROM maintenance_payments other
                       WHERE  other.society_id = mp.society_id
                         AND  other.idempotency_key = mp.idempotency_key
                         AND  other.bill_id = @BillId) THEN NULL ELSE mp.idempotency_key END
            WHERE  mp.id = @PaymentId";

        /// <summary>Adds the unused part of an advance back as an advance row on the same receipt.</summary>
        public const string KeepRemainingAdvance = @"
            INSERT INTO maintenance_payments
                (society_id, flat_id, receipt_id, amount, payment_date, payment_mode_id, reference_number,
                 receipt_url, notes, recorded_by, idempotency_key, created_at, category, outstanding_after_payment)
            SELECT society_id, flat_id, receipt_id, @Amount, payment_date, payment_mode_id, reference_number,
                   receipt_url, 'Advance Payment', recorded_by, @IdempotencyKey, created_at, category, outstanding_after_payment
            FROM   maintenance_payments
            WHERE  id = @PaymentId
            RETURNING id";

        /// <summary>Category names of expenses, for the cash book.</summary>
        public const string ExpenseNames = @"
            SELECT e.date_incurred AS Date, e.amount AS Amount, e.description AS Notes,
                   COALESCE(c.display_name, e.category_code) AS Name
            FROM   expenses e
            LEFT JOIN expense_categories c ON c.code = e.category_code
            WHERE  e.society_id = @SocietyId
              AND  e.is_deleted = FALSE
              AND  (@StartDate::date IS NULL OR e.date_incurred >= @StartDate::date)
              AND  (@EndDate::date IS NULL OR e.date_incurred <= @EndDate::date)
            ORDER  BY e.id";

        public const string SocietyAndOpeningFund = @"
            SELECT s.name AS SocietyName, s.onboarding_date AS StartDate,
                   COALESCE((SELECT SUM(f.amount) FROM society_fund_ledger f
                             WHERE  f.society_id = s.id AND f.entry_type = 'opening_fund' AND f.is_deleted = FALSE), 0) AS OpeningFund
            FROM   societies s
            WHERE  s.id = @SocietyId AND s.is_deleted = FALSE";

        /// <summary>Each receipt and each expense once, oldest first.</summary>
        public const string MoneyEntries = @"
            SELECT MIN(p.payment_date)::date AS Date,
                   CASE WHEN p.category = 'maintenance' THEN 'maintenance' ELSE 'income' END AS Kind,
                   SUM(p.amount) AS Amount,
                   COALESCE(SUM(p.amount) FILTER (WHERE p.category = 'maintenance' AND p.bill_id IS NULL AND p.adjustment_id IS NULL), 0) AS PaidAhead,
                   MAX(f.flat_no) AS FlatNo,
                   CASE p.category WHEN 'parking_income' THEN 'Parking' WHEN 'lift_usage_charges' THEN 'Lift charges'
                                   WHEN 'bank_interest' THEN 'Bank interest' ELSE 'Other income' END AS Type, MAX(p.notes) AS Note
            FROM   maintenance_payments p
            LEFT JOIN flats f ON f.id = p.flat_id
            WHERE  p.society_id = @SocietyId AND p.is_deleted = FALSE AND p.reversed_at IS NULL
            GROUP  BY p.receipt_id, p.category
            UNION ALL
            SELECT e.date_incurred, 'expense', e.amount, 0, NULL, COALESCE(c.display_name, e.category_code),
                   CONCAT_WS(', ', NULLIF(e.vendor, ''), NULLIF(e.description, ''))
            FROM   expenses e
            LEFT JOIN expense_categories c ON c.code = e.category_code
            WHERE  e.society_id = @SocietyId AND e.is_deleted = FALSE
            ORDER  BY 1";

        /// <summary>Every bill. What a flat still owes from before FlatLedger comes as a bill with an empty period.</summary>
        public const string BillsWithPaid = @"
            SELECT f.flat_no AS FlatNo, COALESCE(NULLIF(f.owner_name, ''), f.tenant_name) AS Name,
                   b.period AS Period, b.amount AS Amount, COALESCE(b.paid_amount, 0) AS Paid,
                   (SELECT MAX(p.payment_date)::date FROM maintenance_payments p
                    WHERE p.bill_id = b.id AND p.is_deleted = FALSE AND p.reversed_at IS NULL) AS PaidOn
            FROM   bills b
            JOIN   flats f ON f.id = b.flat_id
            WHERE  b.society_id = @SocietyId AND b.is_deleted = FALSE AND b.status_code <> 'cancelled'
            UNION ALL
            SELECT f.flat_no, COALESCE(NULLIF(f.owner_name, ''), f.tenant_name), '', a.remaining_amount, 0, NULL
            FROM   adjustments a
            JOIN   flats f ON f.id = a.flat_id
            WHERE  a.society_id = @SocietyId AND a.is_deleted = FALSE AND a.entry_type = 'opening_balance' AND a.remaining_amount <> 0";

        /// <summary>
        /// Deleted payments and expenses. A payment keeps who deleted it on its rows; for an expense it is in the audit log.
        /// </summary>
        public const string DeletedEntries = @"
            SELECT * FROM (
                SELECT 'in'::text                    AS Direction,
                       MIN(p.payment_date)           AS Date,
                       SUM(p.amount)                 AS Amount,
                       MAX(f.flat_no)                AS FlatNo,
                       MIN(p.category::text)         AS Category,
                       NULL::text                    AS CategoryName,
                       MAX(p.notes)                  AS Notes,
                       MAX(p.deleted_at)             AS DeletedAt,
                       MAX(u.name)                   AS DeletedByName
                FROM   maintenance_payments p
                LEFT JOIN flats f ON f.id = p.flat_id
                LEFT JOIN users u ON u.id = p.reversed_by
                WHERE  p.society_id = @SocietyId AND p.is_deleted = TRUE
                GROUP  BY p.receipt_id
                UNION ALL
                SELECT 'out', e.date_incurred::timestamptz, e.amount, NULL, e.category_code,
                       COALESCE(c.display_name, e.category_code), e.description, e.deleted_at,
                       (SELECT u.name FROM audit_logs a JOIN users u ON u.id = a.changed_by
                        WHERE  a.society_id = e.society_id AND a.table_name = 'expenses' AND a.action = 'DELETE' AND a.record_id = e.id
                        ORDER  BY a.id DESC LIMIT 1)
                FROM   expenses e
                LEFT JOIN expense_categories c ON c.code = e.category_code
                WHERE  e.society_id = @SocietyId AND e.is_deleted = TRUE
            ) deleted
            ORDER  BY DeletedAt DESC NULLS LAST
            LIMIT  100";

        /// <summary>
        /// The one rule for what each flat owes, used by the dashboard and the dues report:
        /// old dues + unpaid bills − unused advance. A negative balance means the flat is in credit.
        /// </summary>
        public const string MemberDues = @"
            WITH paid AS (
                SELECT bill_id, SUM(amount) AS amount
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND is_deleted = FALSE AND reversed_at IS NULL
                  AND  bill_id IS NOT NULL AND category = 'maintenance'
                GROUP  BY bill_id
            ),
            billed AS (
                SELECT b.flat_id,
                       SUM(b.amount)                    AS total_billed,
                       SUM(COALESCE(p.amount, 0))       AS total_paid,
                       COUNT(*)                         AS total_months,
                       COUNT(*)      FILTER (WHERE b.amount > COALESCE(p.amount, 0)) AS pending_months,
                       MIN(b.period) FILTER (WHERE b.amount > COALESCE(p.amount, 0)) AS oldest_due,
                       MAX(b.period) FILTER (WHERE b.amount > COALESCE(p.amount, 0)) AS latest_due
                FROM   bills b
                LEFT JOIN paid p ON p.bill_id = b.id
                WHERE  b.society_id = @SocietyId AND b.is_deleted = FALSE AND b.status_code <> 'cancelled'
                GROUP  BY b.flat_id
            ),
            opening AS (
                SELECT flat_id, SUM(remaining_amount) AS amount
                FROM   adjustments
                WHERE  society_id = @SocietyId AND entry_type = 'opening_balance' AND is_deleted = FALSE
                GROUP  BY flat_id
            ),
            advance AS (
                SELECT flat_id, SUM(amount) AS amount
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND is_deleted = FALSE AND reversed_at IS NULL
                  AND  bill_id IS NULL AND adjustment_id IS NULL AND category = 'maintenance'
                GROUP  BY flat_id
            )
            SELECT f.id                             AS FlatId,
                   f.public_id                      AS FlatPublicId,
                   f.flat_no                        AS FlatNo,
                   COALESCE(f.owner_name, 'Unknown') AS OwnerName,
                   f.contact_mobile                 AS ContactMobile,
                   COALESCE(b.total_billed, 0)      AS TotalBilled,
                   COALESCE(b.total_paid, 0)        AS TotalPaid,
                   COALESCE(o.amount, 0)            AS OpeningDues,
                   COALESCE(a.amount, 0)            AS Advance,
                   COALESCE(o.amount, 0) + COALESCE(b.total_billed, 0) - COALESCE(b.total_paid, 0)
                       - COALESCE(a.amount, 0)      AS TotalOutstanding,
                   COALESCE(b.pending_months, 0)::int AS PendingMonths,
                   COALESCE(b.total_months, 0)::int   AS TotalMonths,
                   b.oldest_due                     AS OldestDuePeriod,
                   b.latest_due                     AS LatestDuePeriod
            FROM   flats f
            LEFT JOIN billed  b ON b.flat_id = f.id
            LEFT JOIN opening o ON o.flat_id = f.id
            LEFT JOIN advance a ON a.flat_id = f.id
            WHERE  f.society_id = @SocietyId AND f.is_deleted = FALSE
            ORDER  BY TotalOutstanding DESC, f.flat_no";

        /// <summary>What one flat owes now, by the same rule as <see cref="MemberDues"/>.</summary>
        public const string FlatBalance = "SELECT TotalOutstanding FROM (" + MemberDues + ") dues WHERE FlatId = @FlatId";

        /// <summary>
        /// One month for every flat. Later months are left out, so an old month doesn't show newer dues.
        /// </summary>
        public const string MonthByFlat = @"
            WITH paid AS (
                SELECT bill_id, SUM(amount) AS amount
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND is_deleted = FALSE AND reversed_at IS NULL
                  AND  bill_id IS NOT NULL AND category = 'maintenance'
                GROUP  BY bill_id
            ),
            billed AS (
                SELECT b.flat_id,
                       SUM(b.amount)              FILTER (WHERE b.period = @Period) AS amount,
                       SUM(COALESCE(p.amount, 0)) FILTER (WHERE b.period = @Period) AS paid,
                       SUM(b.amount - COALESCE(p.amount, 0)) FILTER (WHERE b.period < @Period) AS earlier_due
                FROM   bills b
                LEFT JOIN paid p ON p.bill_id = b.id
                WHERE  b.society_id = @SocietyId AND b.is_deleted = FALSE AND b.status_code <> 'cancelled'
                  AND  b.period <= @Period
                GROUP  BY b.flat_id
            ),
            opening AS (
                SELECT flat_id, SUM(remaining_amount) AS amount
                FROM   adjustments
                WHERE  society_id = @SocietyId AND entry_type = 'opening_balance' AND is_deleted = FALSE
                GROUP  BY flat_id
            ),
            advance AS (
                SELECT flat_id, SUM(amount) AS amount
                FROM   maintenance_payments
                WHERE  society_id = @SocietyId AND is_deleted = FALSE AND reversed_at IS NULL
                  AND  bill_id IS NULL AND adjustment_id IS NULL AND category = 'maintenance'
                GROUP  BY flat_id
            ),
            last_payment AS (
                SELECT DISTINCT ON (mp.flat_id) mp.flat_id, mp.receipt_id, mp.payment_date
                FROM   maintenance_payments mp
                LEFT JOIN bills b ON b.id = mp.bill_id
                WHERE  mp.society_id = @SocietyId AND mp.is_deleted = FALSE AND mp.reversed_at IS NULL
                  AND  mp.category = 'maintenance'
                  AND  (b.period = @Period OR to_char(mp.payment_date AT TIME ZONE 'UTC', 'YYYY-MM') = @Period)
                ORDER  BY mp.flat_id, mp.payment_date DESC, mp.id DESC
            )
            SELECT f.public_id                       AS FlatPublicId,
                   f.flat_no                         AS FlatNo,
                   f.owner_name                      AS OwnerName,
                   f.contact_mobile                  AS ContactMobile,
                   f.tenant_name                     AS TenantName,
                   f.tenant_mobile                   AS TenantMobile,
                   COALESCE(b.amount, 0)             AS Billed,
                   COALESCE(b.paid, 0)               AS Paid,
                   COALESCE(o.amount, 0) + COALESCE(b.earlier_due, 0) AS OldDues,
                   COALESCE(o.amount, 0) + COALESCE(b.earlier_due, 0) + COALESCE(b.amount, 0)
                       - COALESCE(b.paid, 0) - COALESCE(a.amount, 0) AS ToPay,
                   l.receipt_id                      AS LastReceiptId,
                   l.payment_date                    AS LastPaidOn
            FROM   flats f
            LEFT JOIN billed       b ON b.flat_id = f.id
            LEFT JOIN opening      o ON o.flat_id = f.id
            LEFT JOIN advance      a ON a.flat_id = f.id
            LEFT JOIN last_payment l ON l.flat_id = f.id
            WHERE  f.society_id = @SocietyId AND f.is_deleted = FALSE
            ORDER  BY LENGTH(f.flat_no), f.flat_no";

        // ── Maintenance Summary (4 focused, index-friendly queries) ──────────

        /// <summary>
        /// Total billed amount for a given period and society. Hits the (society_id, period) index on bills.
        /// </summary>
        public const string SummaryTotalCharges = @"
            SELECT COALESCE(SUM(amount), 0)
            FROM   bills
            WHERE  society_id = @SocietyId
              AND  period     = @Period
              AND  is_deleted = FALSE";

        /// <summary>
        /// Total payments already allocated to bills for a specific period. Only rows where bill_id IS NOT NULL are counted, which excludes OpeningBalance clearances and advance rows.
        /// </summary>
        public const string SummaryTotalCollected = @"
            SELECT COALESCE(SUM(mp.amount), 0)
            FROM   maintenance_payments mp
            JOIN   bills b ON b.id = mp.bill_id
            WHERE  b.society_id  = @SocietyId
              AND  b.period      = @Period
              AND  mp.is_deleted = FALSE
              AND  mp.reversed_at IS NULL
              AND  LOWER(CAST(mp.category AS text)) = 'maintenance'";

        /// <summary>
        /// Remaining unpaid balance on bills for the period. Uses (amount − paid_amount) > 0 rather than status_code for accuracy.
        /// </summary>
        public const string SummaryBillOutstanding = @"
            SELECT COALESCE(SUM(GREATEST(b.amount - COALESCE(p.paid_amount, 0), 0)), 0)
            FROM bills b
            LEFT JOIN (
                SELECT bill_id, SUM(amount) AS paid_amount
                FROM maintenance_payments
                WHERE is_deleted = FALSE
                  AND reversed_at IS NULL
                  AND bill_id IS NOT NULL
                  AND LOWER(CAST(category AS text)) = 'maintenance'
                GROUP BY bill_id
            ) p ON p.bill_id = b.id
            WHERE b.society_id = @SocietyId
              AND b.period = @Period
              AND b.is_deleted = FALSE";

        /// <summary>
        /// Sum of all pre-system opening-balance dues still owed across the society. Not period-specific: these dues exist until each flat's adjustment is fully cleared by FIFO payments.
        /// </summary>
        public const string SummaryOpeningBalanceRemaining = @"
            SELECT COALESCE(SUM(remaining_amount), 0)
            FROM   adjustments
            WHERE  society_id       = @SocietyId
              AND  entry_type       = @EntryType
              AND  remaining_amount > 0
              AND  is_deleted       = FALSE";
    }
}
