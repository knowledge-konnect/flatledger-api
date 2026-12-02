namespace SocietyLedger.Infrastructure.Services.Common
{
    /// <summary>
    /// Central location for all raw SQL queries used by DapperService and related services.
    /// </summary>
    public static class SqlQueries
    {
        // ── Maintenance-payment allocation (current month first) ───────────────────────────

        /// <summary>
        /// Checks whether a maintenance payment with the given idempotency key already exists for this society.
        /// Returns fast on duplicate submissions.
        /// </summary>
        public const string CheckMaintenancePaymentIdempotency = @"
            SELECT id, flat_id, receipt_id
            FROM   maintenance_payments
            WHERE  society_id      = @SocietyId
              AND  idempotency_key = @IdempotencyKey
            LIMIT  1";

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
        /// Returns all bills with an outstanding balance for the given flat, ordered newest-period-first (current month first). FOR UPDATE locks each row to prevent concurrent allocations.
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
              AND  b.period <= @PaymentPeriod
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
        /// Updates the accumulated paid amount and derived status on a bill after each FIFO allocation step.
        /// </summary>
        public const string UpdateBillPayment = @"
            UPDATE bills
            SET    paid_amount = @PaidAmount,
                   status_code = @StatusCode,
                   updated_at  = @Now
            WHERE  id = @BillId";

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
                   mp.outstanding_after_payment AS outstanding_after_payment
            FROM   maintenance_payments mp
            LEFT JOIN bills       b ON b.id = mp.bill_id
            LEFT JOIN adjustments a ON a.id = mp.adjustment_id
            WHERE  mp.society_id      = @SocietyId
              AND  mp.idempotency_key = @IdempotencyKey
              AND  mp.is_deleted = FALSE
            ORDER  BY mp.id";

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
