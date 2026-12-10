import { useEffect, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, CheckCircle2, Clock3, ShieldCheck, XCircle, ExternalLink } from "lucide-react";
import { VnPayIcon, MoMoIcon } from "../../../components/icons/PaymentIcons";
import { ticketingApi } from "../../../api/service";
import { PageLoading } from "../../../components/common/PageLoading";
import type { CreateVnPayPaymentResponse, CreateMoMoPaymentResponse, PaymentProvider } from "../../../api/types";

const currency = new Intl.NumberFormat("vi-VN");
const formatMoney = (price: number) => `${currency.format(price)}đ`;

interface PaymentProviderOption {
  id: PaymentProvider;
  name: string;
  description: string;
  icon: React.ReactNode;
}

const PROVIDERS: PaymentProviderOption[] = [
  { id: "VNPAY", name: "VNPay", description: "ATM, Internet Banking, QR Code", icon: <VnPayIcon size={28} /> },
  { id: "MOMO", name: "MoMo", description: "Ví điện tử MoMo", icon: <MoMoIcon size={28} /> },
];

export function PaymentPage() {
  const [searchParams] = useSearchParams();
  const orderId = searchParams.get("orderId") ?? "";
  const navigate = useNavigate();
  const queryClient = useQueryClient();

  const [selectedProvider, setSelectedProvider] = useState<PaymentProvider>("VNPAY");
  const [redirecting, setRedirecting] = useState(false);
  const [selectedBankCode, setSelectedBankCode] = useState<string | undefined>();

  const orderQuery = useQuery({
    queryKey: ["order", orderId],
    queryFn: () => ticketingApi.orders.get(orderId),
    enabled: Boolean(orderId),
  });

  const [secondsLeft, setSecondsLeft] = useState<number | null>(null);
  const [actionError, setActionError] = useState("");

  // VNPay supported bank codes (sandbox subset)
  const VNPAY_BANK_CODES = [
    { code: undefined, label: "Tất cả (Chọn khi thanh toán)" },
    { code: "NCB", label: "Ngân hàng NCB" },
    { code: "VNPAYQR", label: "VNPay QR Code" },
    { code: "INTCARD", label: "Quốc tế (Visa/Master/JCB)" },
    { code: "VNBANK", label: "Vietcombank" },
    { code: "BIDV", label: "BIDV" },
    { code: "MBBANK", label: "MB Bank" },
    { code: "TECHCOMBANK", label: "Techcombank" },
    { code: "ACB", label: "ACB" },
    { code: "VPBANK", label: "VPBank" },
    { code: "VIETINBANK", label: "VietinBank" },
    { code: "AGRIBANK", label: "Agribank" },
    { code: "SHB", label: "SHB" },
    { code: "SCB", label: "SCB" },
    { code: "EXIMBANK", label: "Eximbank" },
    { code: "MSB", label: "MSB" },
    { code: "NAMABANK", label: "Nam A Bank" },
    { code: "HDBANK", label: "HDBank" },
    { code: "DONGA", label: "DongA Bank" },
  ];

  useEffect(() => {
    const expiresAt = orderQuery.data?.expiresAt;
    if (!expiresAt) return;

    const updateTimer = () => {
      const remaining = Math.max(0, Math.ceil((new Date(expiresAt).getTime() - Date.now()) / 1000));
      setSecondsLeft(remaining);
    };

    updateTimer();
    const timer = window.setInterval(updateTimer, 1000);
    return () => window.clearInterval(timer);
  }, [orderQuery.data?.expiresAt]);

  const vnPayMutation = useMutation({
    mutationFn: () => ticketingApi.orders.createVnPayPayment(orderId, selectedBankCode),
    onSuccess: (res: CreateVnPayPaymentResponse) => {
      setActionError("");
      setRedirecting(true);
      window.location.href = res.paymentUrl;
    },
    onError: (err: unknown) => {
      const axiosErr = err as { response?: { data?: { error?: string; detail?: string } }; message?: string };
      setActionError(
        axiosErr.response?.data?.error ??
          axiosErr.response?.data?.detail ??
          axiosErr.message ??
          "Không thể tạo thanh toán VNPay.",
      );
    },
  });

  const moMoMutation = useMutation({
    mutationFn: () => ticketingApi.orders.createMoMoPayment(orderId),
    onSuccess: (res: CreateMoMoPaymentResponse) => {
      setActionError("");
      setRedirecting(true);
      const entryFields = Object.entries(res.fields ?? {});
      if (entryFields.length === 0) {
        const url = new URL(res.payUrl, window.location.origin);
        window.location.href = url.pathname + url.search + url.hash;
        return;
      }
      const form = document.createElement("form");
      form.method = "POST";
      form.action = res.payUrl;
      form.target = "_self";
      entryFields.forEach(([key, value]) => {
        const input = document.createElement("input");
        input.type = "hidden";
        input.name = key;
        input.value = value;
        form.appendChild(input);
      });
      document.body.appendChild(form);
      form.submit();
    },
    onError: (err: unknown) => {
      const axiosErr = err as { response?: { data?: { error?: string; detail?: string } }; message?: string };
      setActionError(
        axiosErr.response?.data?.error ??
          axiosErr.response?.data?.detail ??
          axiosErr.message ??
          "Không thể tạo thanh toán MoMo.",
      );
    },
  });

  const cancelMutation = useMutation({
    mutationFn: () => ticketingApi.orders.cancel(orderId),
    onSuccess: async (res) => {
      setActionError("");
      await queryClient.invalidateQueries({ queryKey: ["order", orderId] });
      navigate(res.redirectUrl || `/payment/return?status=failed&order=${orderId}`, { replace: true });
    },
    onError: (err: unknown) => {
      const axiosErr = err as { response?: { data?: { error?: string; detail?: string } }; message?: string };
      setActionError(
        axiosErr.response?.data?.error ??
          axiosErr.response?.data?.detail ??
          axiosErr.message ??
          "Không thể hủy đơn hàng.",
      );
    },
  });

  if (!orderId) {
    return (
      <div className="checkout-empty">
        <h1>Không tìm thấy mã đơn hàng</h1>
        <p>Vui lòng chọn sự kiện và đặt vé lại.</p>
        <Link to="/" className="btn-primary">
          Về trang chủ
        </Link>
      </div>
    );
  }

  if (orderQuery.isLoading) return <PageLoading />;

  if (orderQuery.isError || !orderQuery.data) {
    return (
      <div className="checkout-empty">
        <h1>Không tải được đơn hàng</h1>
        <p>Đơn hàng không tồn tại hoặc bạn không có quyền truy cập.</p>
        <Link to="/" className="btn-primary">
          Về trang chủ
        </Link>
      </div>
    );
  }

  const order = orderQuery.data;
  const isBusy = vnPayMutation.isPending || moMoMutation.isPending || cancelMutation.isPending;
  const canPay = order.status === "Pending" && secondsLeft !== null && secondsLeft > 0;

  const showBankSelector = selectedProvider === "VNPAY" && canPay && !isBusy && !redirecting;
  const recipientDisplay = [order.customerName, order.customerEmail].filter(Boolean).join(" · ");
  const countdownText =
    secondsLeft !== null
      ? `${String(Math.floor(secondsLeft / 60)).padStart(2, "0")}:${String(secondsLeft % 60).padStart(2, "0")}`
      : null;

  return (
    <div className="mx-auto max-w-[680px] page-enter px-5 pb-20 pt-10 lg:px-8">
      <Link to="/" className="back-link">
        <ArrowLeft size={16} /> Quay lại trang chủ
      </Link>

      <div className="mt-5 rounded-3xl border border-slate-200 bg-white p-7 shadow-sm">
        <div className="flex flex-wrap items-center justify-between gap-3 border-b border-slate-100 pb-5">
          <div>
            <h1 className="text-2xl font-extrabold text-[#182226]">
              Xác nhận đơn hàng <span className="font-mono text-[#F05B45]">{order.orderCode}</span>
            </h1>
          </div>
          {countdownText && (
            <div className="countdown-chip">
              <Clock3 size={16} />
              <span>
                Giữ vé còn <b>{countdownText}</b>
              </span>
            </div>
          )}
        </div>

        <div className="mt-5 space-y-3 text-sm text-[#526066]">
          {recipientDisplay && (
            <div className="flex justify-between gap-4">
              <span>Người nhận vé</span>
              <b className="text-right text-[#182226]">{recipientDisplay}</b>
            </div>
          )}
          <div className="flex justify-between gap-4">
            <span>Sự kiện</span>
            <b className="text-right text-[#182226]">{order.eventTitle}</b>
          </div>
          {order.items.map((item) => (
            <div key={item.ticketTypeId} className="flex justify-between gap-4">
              <span>
                {item.ticketTypeName} × {item.quantity}
              </span>
              <b className="text-[#182226]">{formatMoney(item.unitPrice * item.quantity)}</b>
            </div>
          ))}
          <div className="flex justify-between gap-4">
            <span>Phí dịch vụ</span>
            <b className="text-[#182226]">Miễn phí</b>
          </div>
          <div className="flex justify-between border-t border-slate-100 pt-3 text-base">
            <span className="font-bold text-[#182226]">Tổng thanh toán</span>
            <b className="text-lg font-extrabold text-[#F05B45]">{formatMoney(order.totalAmount)}</b>
          </div>
        </div>

        <div className="mt-5 flex items-start gap-2.5 rounded-2xl border border-slate-200 bg-slate-50 px-4 py-3 text-xs text-[#526066]">
          <ShieldCheck size={16} className="mt-0.5 shrink-0 text-emerald-600" />
          <span>
            Vé điện tử chỉ được phát hành sau khi bạn xác nhận thanh toán và lượt giữ vé vẫn còn hiệu lực.
          </span>
        </div>

        {/* Payment Provider Selection */}
        <div className="mt-6">
          <h3 className="text-sm font-semibold text-[#182226] mb-3">Chọn phương thức thanh toán</h3>
          <div className="grid grid-cols-2 gap-3">
            {PROVIDERS.map((provider) => (
              <button
                key={provider.id}
                type="button"
                disabled={!canPay || isBusy || redirecting}
                onClick={() => setSelectedProvider(provider.id)}
                className={`relative flex flex-col items-center p-4 rounded-2xl border-2 transition-all ${
                  selectedProvider === provider.id
                    ? "border-[#F05B45] bg-red-50"
                    : "border-slate-200 hover:border-slate-300"
                }`}
              >
                <span className="text-3xl mb-2">{provider.icon}</span>
                <span className="font-semibold text-[#182226]">{provider.name}</span>
                <span className="text-xs text-[#526066] text-center">{provider.description}</span>
                {selectedProvider === provider.id && (
                  <div className="absolute top-2 right-2 w-5 h-5 rounded-full border-2 border-[#F05B45] bg-[#F05B45] flex items-center justify-center">
                    <CheckCircle2 size={10} className="text-white" />
                  </div>
                )}
              </button>
            ))}
          </div>
        </div>

        {showBankSelector && (
          <div className="mt-4">
            <label className="block text-sm font-medium text-[#182226] mb-2">
              Chọn ngân hàng / phương thức (tuỳ chọn)
            </label>
            <select
              value={selectedBankCode ?? ""}
              onChange={(e) => setSelectedBankCode(e.target.value || undefined)}
              disabled={isBusy || redirecting}
              className="w-full px-4 py-2.5 rounded-xl border border-slate-200 bg-white text-[#182226] focus:outline-none focus:ring-2 focus:ring-[#F05B45] focus:border-transparent transition"
            >
              {VNPAY_BANK_CODES.map((bank) => (
                <option key={bank.code ?? "all"} value={bank.code ?? ""}>
                  {bank.label}
                </option>
              ))}
            </select>
            <p className="mt-1 text-xs text-[#526066]">
              Để trống để chọn trên trang VNPay. Mã ngân hàng: <code className="font-mono">vnp_BankCode</code>.
            </p>
          </div>
        )}

        {actionError && <div className="alert-error mt-4">{actionError}</div>}

        <div className="mt-6 flex flex-col gap-3 sm:flex-row">
          <button
            type="button"
            disabled={!canPay || isBusy || redirecting}
            onClick={() => {
              if (selectedProvider === "VNPAY") {
                vnPayMutation.mutate();
              } else {
                moMoMutation.mutate();
              }
            }}
            className="btn-primary flex-1 justify-center"
          >
            {selectedProvider === "VNPAY" ? <VnPayIcon size={17} /> : <MoMoIcon size={17} />}
            {vnPayMutation.isPending || moMoMutation.isPending
              ? "Đang chuyển hướng..."
              : `Thanh toán bằng ${selectedProvider === "VNPAY" ? "VNPay" : "MoMo"}`}
            <ExternalLink size={17} />
          </button>
          <button
            type="button"
            disabled={isBusy || order.status !== "Pending" || redirecting}
            onClick={() => cancelMutation.mutate()}
            className="btn-outline flex-1 justify-center"
          >
            <XCircle size={17} />
            {cancelMutation.isPending ? "Đang hủy..." : "Hủy giao dịch"}
          </button>
        </div>
      </div>
    </div>
  );
}