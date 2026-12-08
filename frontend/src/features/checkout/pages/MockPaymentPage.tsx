import { useEffect, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, CheckCircle2, Clock3, ShieldCheck, XCircle } from "lucide-react";
import { ticketingApi } from "../../../api/service";
import { PageLoading } from "../../../components/common/PageLoading";

const currency = new Intl.NumberFormat("vi-VN");
const formatMoney = (price: number) => `${currency.format(price)}đ`;

export function MockPaymentPage() {
  const [searchParams] = useSearchParams();
  const orderId = searchParams.get("orderId") ?? "";
  const navigate = useNavigate();
  const queryClient = useQueryClient();

  const orderQuery = useQuery({
    queryKey: ["order", orderId],
    queryFn: () => ticketingApi.orders.get(orderId),
    enabled: Boolean(orderId),
  });

  const [secondsLeft, setSecondsLeft] = useState<number | null>(null);
  const [actionError, setActionError] = useState("");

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

  const confirmMutation = useMutation({
    mutationFn: () => ticketingApi.orders.confirmMock(orderId),
    onSuccess: async (res) => {
      setActionError("");
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["tickets"] }),
        queryClient.invalidateQueries({ queryKey: ["order", orderId] }),
      ]);
      navigate(res.redirectUrl || `/payment/return?status=success&order=${orderId}`, { replace: true });
    },
    onError: (err: unknown) => {
      const axiosErr = err as { response?: { data?: { error?: string; detail?: string } }; message?: string };
      setActionError(
        axiosErr.response?.data?.error ??
          axiosErr.response?.data?.detail ??
          axiosErr.message ??
          "Không thể xác nhận thanh toán.",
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
  const isBusy = confirmMutation.isPending || cancelMutation.isPending;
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

        {actionError && <div className="alert-error mt-4">{actionError}</div>}

        <div className="mt-6 flex flex-col gap-3 sm:flex-row">
          <button
            type="button"
            disabled={isBusy || order.status !== "Pending" || secondsLeft === 0}
            onClick={() => confirmMutation.mutate()}
            className="btn-primary flex-1 justify-center"
          >
            <CheckCircle2 size={17} />
            {confirmMutation.isPending ? "Đang xác nhận..." : "Xác nhận thanh toán"}
          </button>
          <button
            type="button"
            disabled={isBusy || order.status !== "Pending"}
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
