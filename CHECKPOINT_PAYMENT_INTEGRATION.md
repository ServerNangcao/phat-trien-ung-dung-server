# CHECKPOINT: VNPay + MoMo Payment Integration
**Date:** 2026-12-08
**Status:** ✅ COMPLETE - All tests passing, builds successful

---

## ✅ WHAT WAS IMPLEMENTED

### Backend (Orders Module)

| File | Purpose |
|------|---------|
| `Orders.Internal/Infrastructure/Payment/PaymentOptions.cs` | Configuration model for VNPay/MoMo |
| `Orders.Internal/Infrastructure/Payment/VnPayPaymentService.cs` | VNPay HMAC-SHA512 signing, IPN verification |
| `Orders.Internal/Infrastructure/Payment/MoMoPaymentService.cs` | MoMo v2 HMAC-SHA256 signing, form POST, IPN |
| `Orders.Internal/Api/OrdersModule.cs` | 6 new payment endpoints + DI registration |

**New API Endpoints:**
```
POST /api/payments/vnpay/create     → Create VNPay payment URL
POST /api/payments/vnpay/ipn        → VNPay IPN callback (anonymous)
GET  /api/payments/vnpay/return     → VNPay browser redirect
POST /api/payments/momo/create      → Create MoMo payment request
POST /api/payments/momo/ipn         → MoMo IPN callback (anonymous)
GET  /api/payments/momo/return      → MoMo app redirect
```

**Payment State Machine (shared):**
- `Pending` → IPN success → `Paid` + issue tickets
- `Expired` → IPN success → `PaidAfterExpiry` + auto `RefundRequest` (ADR-0003)
- `Cancelled` → late IPN swallowed (idempotent gate)

**Config (appsettings.json):**
```json
"Payment": {
  "Mode": "Simulated|Live",
  "VnPay": { "TmnCode": "", "HashSecret": "", "CreateUrl": "https://sandbox.vnpayment.vn/...", "ReturnUrl": "", "IpvUrl": "" },
  "MoMo": { "PartnerCode": "", "AccessKey": "", "SecretKey": "", "CreateUrl": "https://test-payment.momo.vn/...", "ReturnUrl": "", "NotifyUrl": "" }
}
```

---

### Frontend

| File | Purpose |
|------|---------|
| `frontend/src/features/checkout/pages/PaymentPage.tsx` | **NEW** - Provider selection (VNPay/MoMo cards), countdown, order summary |
| `frontend/src/api/types.ts` | Added `CheckoutResponse`, `CreateVnPayPaymentResponse`, `CreateMoMoPaymentResponse`, `PaymentProviderOption` |
| `frontend/src/api/service.ts` | Added `createVnPayPayment()`, `createMoMoPayment()`, `getPaymentProviders()` |
| `frontend/src/api/demo.ts` | Updated mock checkout to return full `CheckoutResponse` |
| `frontend/src/app/App.tsx` | Route: `/checkout/mock-pay` → `/checkout/payment` |
| `frontend/src/features/checkout/pages/CheckoutPage.tsx` | Navigate to `/checkout/payment?orderId={id}` |

**Payment Flow:**
1. User clicks "Thanh toán bằng VNPay" → `window.location.href = paymentUrl`
2. User clicks "Thanh toán bằng MoMo" → Dynamic form POST to MoMo endpoint
3. After payment → redirect to `/payment/return?status=success|failed&order={id}`

---

## ✅ VERIFICATION

```bash
# Backend
dotnet build     # ✅ 0 errors
dotnet test      # ✅ 72 Architecture + 170 Integration tests PASS

# Frontend
npm run build    # ✅ tsc + vite build successful
```

---

## 📋 PLAN FOR TOMORROW (CONTINUATION)

### 1. Production Credentials Setup (Priority)
```bash
# VNPay: https://sandbox.vnpayment.vn/devreg/
# MoMo: https://developers.momo.vn/

dotnet user-secrets set "Payment:VnPay:TmnCode" "YOUR_TMN" --project src/Modules/Orders/Orders.Api
dotnet user-secrets set "Payment:VnPay:HashSecret" "YOUR_SECRET" --project src/Modules/Orders/Orders.Api
dotnet user-secrets set "Payment:MoMo:PartnerCode" "YOUR_PARTNER" --project src/Modules/Orders/Orders.Api
dotnet user-secrets set "Payment:MoMo:AccessKey" "YOUR_ACCESS" --project src/Modules/Orders/Orders.Api
dotnet user-secrets set "Payment:MoMo:SecretKey" "YOUR_SECRET" --project src/Modules/Orders/Orders.Api

# Then set Payment:Mode = "Live" in env
```

### 2. Optional Enhancements
- [x] Add bank selection dropdown for VNPay (VNPAYQR, INTCARD, etc.)
- [x] Add webhook logging dashboard in admin-ui
- [ ] E2E test with real sandbox credentials
- [x] Add payment method icons (SVG) instead of emoji

### 3. Documentation
- [x] Update API docs with payment endpoints
- [x] Document IPN URL configuration for production (ngrok/cloudflare tunnel)

## 📖 IPN Tunnel Setup Guide

VNPay and MoMo require a publicly reachable HTTPS URL for their IPN (Instant Payment Notification) callbacks.
In production, this is your deployed domain (e.g., `https://api.yourdomain.com/api/payments/vnpay/ipn`).
For local development, expose your local Orders.Api (port 5001) with one of:

**ngrok (quick, free tier):**
```bash
# Start ngrok forwarding to local Orders.Api
ngrok http 5001
# Copy the https URL (e.g., https://abcd-1234.ngrok-free.app)

# Update appsettings.Development.json or user-secrets
dotnet user-secrets set "Payment:VnPay:IpvUrl" "https://abcd-1234.ngrok-free.app/api/payments/vnpay/ipn" --project src/Modules/Orders/Orders.Api
dotnet user-secrets set "Payment:MoMo:NotifyUrl" "https://abcd-1234.ngrok-free.app/api/payments/momo/ipn" --project src/Modules/Orders/Orders.Api

# Also set ReturnUrl if you want the browser redirect to hit local
set "Payment:VnPay:ReturnUrl" "https://abcd-1234.ngrok-free.app/api/payments/vnpay/return"
```

**Cloudflare Tunnel (free, persistent domain):**
```bash
# Install cloudflared
cloudflared tunnel login
cloudflared tunnel create ticketing-local
cloudflared tunnel route dns ticketing-local api.yourdomain.com
# Or use a try tunnel for quick testing
cloudflared tunnel --url http://localhost:5001

# Use the generated https URL in appsettings/user-secrets as above
```

**Production DNS:**
- A/AAAA record → your load balancer / ingress IP
- TLS terminated at ingress (Cloudflare, AWS ALB, etc.)
- `Payment:VnPay:IpvUrl` and `Payment:MoMo:NotifyUrl` point to `https://api.yourdomain.com/api/payments/...`
- `Payment:VnPay:ReturnUrl` and `Payment:MoMo:ReturnUrl` point to your frontend payment return page

> **Note:** VNPay sandbox only accepts `IpvUrl` on port 80/443 (no custom ports).
> MoMo sandbox accepts any port in the URL. For local testing, use a tunnel.

---

## 🔧 KEY TECHNICAL NOTES

**Namespace isolation:** Payment services moved to `Orders.Internal.PaymentServices` to avoid collision with `Payment` domain entity.

**Architecture test fix:** All payment classes made `internal` (only `OrdersModule` is public per module boundary rules).

**Frontend demo mode:** Works without backend credentials — uses localStorage mock flow.

**IPN handling:** Both gateways use same order state machine via shared logic in IPN endpoints.

---

## 📁 FILES MODIFIED/CREATED

### Backend (13 files)
```
src/Modules/Orders/Orders.Internal/Infrastructure/Payment/
  ├── PaymentOptions.cs          (NEW)
  ├── VnPayPaymentService.cs     (NEW)
  ├── MoMoPaymentService.cs      (NEW)
src/Modules/Orders/Orders.Internal/Api/
  └── OrdersModule.cs            (MODIFIED: +DI, +6 endpoints)
src/Api/Ticketing.Api/
  ├── appsettings.json           (MODIFIED: Payment config)
  └── appsettings.Development.json (MODIFIED: Payment config with localhost URLs)
```

### Frontend (6 files)
```
src/features/checkout/pages/
  ├── PaymentPage.tsx            (NEW - replaces MockPaymentPage.tsx)
src/api/
  ├── types.ts                   (MODIFIED: +Payment types)
  ├── service.ts                 (MODIFIED: +Payment API methods)
  └── demo.ts                    (MODIFIED: demo checkout response)
src/app/
  └── App.tsx                    (MODIFIED: route + import)
src/features/checkout/pages/
  └── CheckoutPage.tsx           (MODIFIED: navigate to /checkout/payment)
```

---

**Ready to resume:** Just run `dotnet test` and `npm run build` to verify, then proceed with sandbox credential configuration.