using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SocietyLedger.Shared
{
    public static class ApiRoutes
    {
        public const string AUTH = "/api/auth";
        public const string USERS = "/api/users";
        public const string DASHBOARD = "/api/dashboard";
        public const string SOCIETIES = "/api/societies";
        public const string NOTIFICATIONS = "/api/notifications";
        public const string FLATS = "/api/flats";
        public const string BILLING = "/api/billing";
        public const string EXPENSES = "/api/expenses";
        public const string SUBSCRIPTIONS = "/api/subscriptions";
        public const string INVOICES = "/api/invoices";
        public const string PLANS = "/api/plans";
        public const string PAYMENTS = "/api/payments";
        public const string MAINTENANCE_PAYMENTS = "/api/maintenance-payments";
        public const string INCOME_PAYMENTS = "/api/income-payments";
        public const string PAYMENT_MODES = "/api/payment-modes";
        public const string OPENING_BALANCE = "/api/opening-balance";
        public const string REPORTS = "/api/reports";

        // SaaS Admin module — isolated from society routes
        public const string ADMIN_AUTH = "/api/admin/auth";
        public const string ADMIN_PLANS = "/api/admin/plans";
        public const string ADMIN_SOCIETIES = "/api/admin/societies";
        public const string ADMIN_USERS = "/api/admin/users";
        public const string ADMIN_SUBSCRIPTIONS = "/api/admin/subscriptions";
        public const string ADMIN_PAYMENTS = "/api/admin/payments";
        public const string ADMIN_BILLS = "/api/admin/bills";
        public const string ADMIN_INVOICES = "/api/admin/invoices";
        public const string ADMIN_SETTINGS = "/api/admin/settings";

        public const string CONTACT = "/api/contact";
    }
}
