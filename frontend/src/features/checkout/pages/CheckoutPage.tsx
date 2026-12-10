import { useEffect, useState } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, ArrowRight, Clock3, Ticket } from "lucide-react";
import { isDemoMode } from "../../../api/client";
import { ticketingApi } from "../../../api/service";
import type { Reservation, UserSession } from "../../../api/types";

const currency = new Intl.NumberFormat("vi-VN");
const formatMoney = (price: number) => `${currency.format(price)}đ`;
const formatDate = (date: string) =>
  new Intl.DateTimeFormat("vi-VN", {
    weekday: "short",
    day: "2-digit",
    month: "short",
  }).format(new Date(`${date}T12:00:00`));

export function CheckoutPage({ user }: { user: UserSession | null }) {
  const { id = "" } = useParams();
  const navigate = useNavigate();
  const queryClient = useQueryClient();

  const [reservation] = useState<Reservation | null>(() => {
    try {
      const saved = sessionStorage.getItem("ticketing.reservation");
      return saved ? (JSON.parse(saved) as Reservation) : null;
    } catch {
      sessionStorage.removeItem("ticketing.reservation");
      return null;
    }
  });

  const [seconds, setSeconds] = useState(() =>
    reservation ? Math.max(0, Math.ceil((reservation.expiresAt - Date.now()) / 1000)) : 0,
  );

  const isMatchingEvent =
    !!reservation && (reservation.eventId === id || reservation.eventSlug === id);

  const eventQuery = useQuery({
    queryKey: ["event", id],
    queryFn: () => ticketingApi.event(id),
    enabled: isMatchingEvent,
  });

  useEffect(() => {
    if (!reservation) return;
    const interval = window.setInterval(
      () => setSeconds(Math.max(0, Math.ceil((reservation.expiresAt - Date.now()) / 1000))),
      1000,
    );
    return () => window.clearInterval(interval);
  }, [reservation]);

  const checkoutMutation = useMutation({
    mutationFn: async () => {
      if (!reservation) throw new Error("Không tìm thấy vé đang giữ.");
      if (!user) throw new Error("Vui lòng đăng nhập để tiếp tục thanh toán.");
      return ticketingApi.checkout({
        reservationId: reservation.id,
        name: user.name,
        email: user.email ?? "",
        phone: user.phoneNumber ?? "",
      });
    },
    onSuccess: async (result) => {
      sessionStorage.removeItem("ticketing.reservation");
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["tickets"] }),
        queryClient.invalidateQueries({ queryKey: ["event", id] }),
      ]);
      if (isDemoMode) {
        navigate(`/checkout/payment?orderId=${result.orderId}`);
      } else if (result.paymentUrl.startsWith("/") && !result.paymentUrl.startsWith("//")) {
        navigate(`/checkout/payment?orderId=${result.orderId}`);
      } else {
        throw new Error("Đường dẫn thanh toán không hợp lệ.");
      }
    },
  });

  if (!isMatchingEvent) {
    return (
      <div className="checkout-empty">
        <Ticket size={32} />
        <h1>Chưa có vé đang giữ</h1>
        <p>Chọn hạng vé để bắt đầu đặt chỗ nhé.</p>
        <Link to={`/events/${id}`} className="btn-primary">
          Quay lại sự kiện <ArrowRight size={17} />
        </Link>
      </div>
    );
  }

  if (seconds <= 0) {
    return (
      <div className="checkout-empty">
        <Clock3 size={32} />
        <h1>Hết thời gian giữ vé</h1>
        <p>Để đảm bảo số lượng vé chính xác, bạn cần chọn vé lại.</p>
        <Link to={`/events/${id}`} className="btn-primary">
          Chọn vé lại <ArrowRight size={17} />
        </Link>
      </div>
    );
  }

  const event = eventQuery.data;
  const tier = event?.tiers?.find((item) => item.id === reservation.tierId) ?? event?.tiers?.[0];
  const time = `${String(Math.floor(seconds / 60)).padStart(2, "0")}:${String(seconds % 60).padStart(2, "0")}`;
  const recipientDisplay = [user?.name, user?.email, user?.phoneNumber].filter(Boolean).join(" · ");

  return (
    <div className="mx-auto max-w-[680px] page-enter px-5 pb-20 pt-9 lg:px-8">
      <Link to={`/events/${id}`} className="back-link">
        <ArrowLeft size={16} /> Quay lại chọn vé
      </Link>

      <div className="checkout-heading">
        <div>
          <h1>
            Hoàn tất <em>đặt vé.</em>
          </h1>
        </div>
        <div className="countdown-chip">
          <Clock3 size={17} />
          <span>
            Vé được giữ trong <b>{time}</b>
          </span>
        </div>
      </div>

      <aside className="order-summary">
        <h2>Đơn hàng của bạn</h2>
        {event && (
          <div className="summary-event">
            <img src={event.image} alt="" />
            <div>
              <b>{event.title}</b>
              <span>
                {formatDate(event.date)} · {event.time}
              </span>
              <span>{event.venue}</span>
            </div>
          </div>
        )}

        {recipientDisplay && (
          <div className="summary-line">
            <span>Người nhận vé</span>
            <b>{recipientDisplay}</b>
          </div>
        )}

        <div className="summary-line">
          <span>
            {tier?.name ?? "Vé"} × {reservation.quantity}
          </span>
          <b>{formatMoney((tier?.price ?? 0) * reservation.quantity)}</b>
        </div>
        <div className="summary-line subtle">
          <span>Phí dịch vụ</span>
          <b>Miễn phí</b>
        </div>
        <div className="summary-total">
          <span>Tổng thanh toán</span>
          <b>{formatMoney((tier?.price ?? 0) * reservation.quantity)}</b>
        </div>

        {checkoutMutation.isError && (
          <div className="alert-error mb-4">{(checkoutMutation.error as Error).message}</div>
        )}

        <button
          type="button"
          className="btn-primary w-full justify-center"
          disabled={checkoutMutation.isPending}
          onClick={() => checkoutMutation.mutate()}
        >
          {checkoutMutation.isPending ? "Đang tạo đơn..." : "Tiếp tục thanh toán"}{" "}
          <ArrowRight size={17} />
        </button>
      </aside>
    </div>
  );
}
