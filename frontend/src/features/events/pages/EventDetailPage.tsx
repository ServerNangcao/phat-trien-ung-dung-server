import { useEffect, useState } from "react";
import { Link, useLocation, useNavigate, useParams } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import axios from "axios";
import {
  ArrowLeft,
  ArrowRight,
  ArrowUpRight,
  BadgeCheck,
  CalendarDays,
  MapPin,
  Minus,
  Plus,
} from "lucide-react";
import { isDemoMode } from "../../../api/client";
import { ticketingApi } from "../../../api/service";
import type { UserSession } from "../../../api/types";
import { PageLoading } from "../../../components/common/PageLoading";
import { PageMissing } from "../../../components/common/PageMissing";
import { TicketTierOption } from "../components/TicketTierOption";
import {
  computeMaxSelectableQuantity,
  getEventStockSummary,
  resolveSelectableTier,
} from "../utils/ticket-stock";

const currency = new Intl.NumberFormat("vi-VN");
const formatMoney = (price: number) => `${currency.format(price)}đ`;
const formatDate = (date?: string) => {
  if (!date) return "Sắp diễn ra";
  const d = date.includes("T") ? new Date(date) : new Date(`${date}T12:00:00`);
  if (isNaN(d.getTime())) return date;
  return new Intl.DateTimeFormat("vi-VN", {
    weekday: "short",
    day: "2-digit",
    month: "short",
  }).format(d);
};

const DEFAULT_COVER = "https://cdn.sukienbanve.id.vn/midnight-jazz.jpg";

function getReserveErrorMessage(err: unknown): string {
  if (axios.isAxiosError(err)) {
    if (err.response?.status === 401) {
      return "Vui lòng đăng nhập để tiếp tục giữ vé.";
    }
    const data = err.response?.data as
      | { error?: string; detail?: string; message?: string }
      | undefined;
    return data?.error || data?.detail || data?.message || "Không thể giữ vé. Vui lòng thử lại.";
  }
  return (err as Error)?.message || "Không thể giữ vé. Vui lòng thử lại.";
}

export function EventDetailPage({ user }: { user: UserSession | null }) {
  const { id = "" } = useParams();
  const location = useLocation();
  const queryClient = useQueryClient();
  const eventQuery = useQuery({
    queryKey: ["event", id],
    queryFn: () => ticketingApi.event(id),
    staleTime: 0,
    refetchOnMount: "always",
    refetchOnWindowFocus: true,
    refetchInterval: (query) => {
      const status = query.state.data?.status;
      return status === "Cancelled" || status === "Ended" || status === "Rejected" ? false : 15_000;
    },
  });

  const [selectedTier, setSelectedTier] = useState("");
  const [quantity, setQuantity] = useState(1);
  const navigate = useNavigate();

  const rawEvent = eventQuery.data;
  const tiers = rawEvent?.tiers ?? [];
  const tier = resolveSelectableTier(tiers, selectedTier);
  const maxOrderLimit = tier?.maxPerOrder ?? 6;
  const maxSelectable = computeMaxSelectableQuantity(tier);
  const isSelectedTierSoldOut = !tier || tier.remaining <= 0;
  const stockSummary = getEventStockSummary(rawEvent?.status, tiers);

  const reserveMutation = useMutation({
    mutationFn: async () => {
      if (!user) throw new Error("Vui lòng đăng nhập để tiếp tục mua vé.");
      const eventData = eventQuery.data;
      const targetTier = resolveSelectableTier(eventData?.tiers ?? [], selectedTier);
      if (!eventData || !targetTier) throw new Error("Sự kiện chưa có hạng vé để đặt.");
      if (targetTier.remaining <= 0) throw new Error("Hạng vé đã hết, không thể đặt.");

      const reservation = await ticketingApi.reserve(eventData.rawId || eventData.id, targetTier.id, quantity);
      sessionStorage.setItem(
        "ticketing.reservation",
        JSON.stringify({ ...reservation, eventSlug: id }),
      );

      const checkoutResult = await ticketingApi.checkout({
        reservationId: reservation.id,
        name: user.name,
        email: user.email ?? "",
        phone: user.phoneNumber ?? "",
      });
      sessionStorage.removeItem("ticketing.reservation");
      return checkoutResult;
    },
    onSuccess: async (result) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["tickets"] }),
        queryClient.invalidateQueries({ queryKey: ["event", id] }),
      ]);
      if (isDemoMode || (result.paymentUrl.startsWith("/") && !result.paymentUrl.startsWith("//"))) {
        navigate(result.paymentUrl);
      } else {
        throw new Error("Đường dẫn thanh toán không hợp lệ.");
      }
    },
    onError: () => {
      void queryClient.invalidateQueries({ queryKey: ["event", id] });
    },
  });

  useEffect(() => {
    setQuantity((prev) => (maxSelectable > 0 ? Math.min(Math.max(1, prev), maxSelectable) : 0));
  }, [maxSelectable]);

  if (eventQuery.isLoading) return <PageLoading />;
  if (eventQuery.isError || !rawEvent) return <PageMissing />;

  const event = rawEvent;
  const isCancelled = event.status === "Cancelled";
  const isUnavailable = isCancelled || event.status === "Ended" || event.status === "Rejected";

  return (
    <div className="mx-auto max-w-[1240px] page-enter px-5 pb-20 pt-7 lg:px-8">
      <Link to="/" className="back-link">
        <ArrowLeft size={16} /> Tất cả sự kiện
      </Link>

      <div className="detail-hero">
        <img
          src={event.image || DEFAULT_COVER}
          alt={event.title}
          onError={(e) => {
            (e.currentTarget as HTMLImageElement).src = DEFAULT_COVER;
          }}
        />
        <div className="detail-hero-shade" />
        <div className="detail-hero-copy">
          <span className="event-type !static">{event.category}</span>
          <h1>{event.title}</h1>
          <p>
            <CalendarDays size={17} /> {formatDate(event.date)} · {event.time}
            <span className="detail-divider">/</span>
            <MapPin size={17} /> {event.venue}
          </p>
        </div>
      </div>

      <div className="detail-layout">
        <article className="detail-content">
          {isUnavailable && (
            <div className="mb-6 rounded-2xl border border-rose-200 bg-rose-50 px-5 py-4 text-sm text-rose-800">
              <p className="font-bold">
                {isCancelled
                  ? "Sự kiện này đã bị hủy."
                  : event.status === "Ended"
                    ? "Sự kiện này đã kết thúc."
                    : "Sự kiện này hiện không khả dụng."}
              </p>
              {event.rejectReason && (
                <p className="mt-1 text-xs text-rose-700">Lý do: {event.rejectReason}</p>
              )}
            </div>
          )}

          <div className="organizer-line">
            <div className="organizer-avatar">{event.organizer.slice(0, 1)}</div>
            <div>
              <span>ĐƯỢC TỔ CHỨC BỞI</span>
              <b>{event.organizer}</b>
            </div>
            <span className="verified">
              <BadgeCheck size={16} /> Đã xác thực
            </span>
          </div>

          <div className="prose-copy">
            <h2>Về sự kiện này</h2>
            <p>{event.description}</p>
            <p>
              Hẹn gặp bạn ở một buổi tối thật khác. Đừng quên đến sớm để tận hưởng trọn vẹn không khí
              và chuẩn bị sẵn vé điện tử trên điện thoại.
            </p>

            <h2>Lịch trình</h2>
            <div className="timeline">
              <span>18:30</span>
              <p>
                <b>Mở cửa đón khách</b>
                <br />
                Check-in và làm quen với không gian
              </p>
            </div>
            <div className="timeline">
              <span>19:30</span>
              <p>
                <b>Chương trình bắt đầu</b>
                <br />
                Trải nghiệm chính thức mở màn
              </p>
            </div>

            <h2>Địa điểm</h2>
            <div className="map-card">
              <div className="map-grid">
                <MapPin size={24} />
              </div>
              <div>
                <b>{event.venue}</b>
                <span>{event.location}</span>
              </div>
              <a
                href={`https://maps.google.com/?q=${encodeURIComponent(event.venue)}`}
                target="_blank"
                rel="noreferrer"
              >
                Mở bản đồ <ArrowUpRight size={14} />
              </a>
            </div>
          </div>
        </article>

        <aside className="ticket-panel">
          <div className="ticket-panel-heading">
            <span>VÉ THAM DỰ</span>
          </div>

          {isUnavailable ? (
            <div className="space-y-4 pt-2">
              <h2>
                {isCancelled ? "Sự kiện đã bị hủy." : "Sự kiện không còn mở bán."}
              </h2>
              <p className="text-sm text-[#526066]">
                {isCancelled
                  ? "Ban quản trị đã hủy sự kiện này nên hệ thống đã ngừng tiếp nhận giữ vé và đặt vé mới."
                  : "Sự kiện này hiện đã đóng cổng bán vé."}
              </p>
              <Link to="/" className="btn-primary w-full justify-center">
                Khám phá sự kiện khác <ArrowRight size={17} />
              </Link>
            </div>
          ) : rawEvent.ticketTypesLoadError ? (
            <div className="space-y-4 pt-2">
              <h2>Không thể tải thông tin hạng vé</h2>
              <p className="text-sm text-[#526066]">
                Không thể tải thông tin hạng vé và số lượng còn lại. Vui lòng thử lại.
              </p>
              <button
                type="button"
                className="btn-primary w-full justify-center"
                onClick={() => {
                  void eventQuery.refetch();
                }}
              >
                Tải lại
              </button>
            </div>
          ) : stockSummary.hasNoTiers ? (
            <div className="space-y-4 pt-2">
              <h2>Chưa có hạng vé mở bán</h2>
              <p className="text-sm text-[#526066]">
                Sự kiện này hiện chưa có hạng vé mở bán.
              </p>
              <Link to="/" className="btn-primary w-full justify-center">
                Khám phá sự kiện khác <ArrowRight size={17} />
              </Link>
            </div>
          ) : (
            <>
              <h2>
                Chọn trải nghiệm
                <br />
                của bạn.
              </h2>

              <div className="tier-list">
                {tiers.map((item) => (
                  <TicketTierOption
                    key={item.id}
                    tier={item}
                    selected={tier?.id === item.id}
                    onSelect={() => {
                      setSelectedTier(item.id);
                      reserveMutation.reset();
                    }}
                  />
                ))}
              </div>

              <div className="quantity-row">
                <div>
                  <b>Số lượng vé</b>
                  <small>
                    {isSelectedTierSoldOut
                      ? "Hạng vé này đã hết"
                      : `Tối đa ${maxOrderLimit} vé / đơn`}
                  </small>
                </div>
                <div className="quantity-picker">
                  <button
                    type="button"
                    disabled={isSelectedTierSoldOut || quantity <= 1}
                    onClick={() => {
                      setQuantity(quantity - 1);
                      reserveMutation.reset();
                    }}
                    aria-label="Giảm số lượng"
                  >
                    <Minus size={15} />
                  </button>
                  <b>{quantity}</b>
                  <button
                    type="button"
                    disabled={isSelectedTierSoldOut || quantity >= maxSelectable}
                    onClick={() => {
                      setQuantity(quantity + 1);
                      reserveMutation.reset();
                    }}
                    aria-label="Tăng số lượng"
                  >
                    <Plus size={15} />
                  </button>
                </div>
              </div>

              <div className="total-row">
                <span>Tổng cộng</span>
                <b>{formatMoney((tier?.price ?? 0) * quantity)}</b>
              </div>

              <button
                type="button"
                className="btn-primary w-full justify-center"
                disabled={reserveMutation.isPending || isSelectedTierSoldOut || stockSummary.allSoldOut}
                onClick={() => {
                  if (!user) {
                    navigate("/login", { state: { from: location } });
                    return;
                  }
                  reserveMutation.mutate();
                }}
              >
                {stockSummary.allSoldOut
                  ? "Đã hết vé"
                  : isSelectedTierSoldOut
                    ? "Hạng vé đã hết"
                    : !user
                      ? "Đăng nhập để mua vé"
                      : reserveMutation.isPending
                        ? "Đang tạo đơn..."
                        : "Tiếp tục thanh toán"}{" "}
                {!stockSummary.allSoldOut && !isSelectedTierSoldOut && <ArrowRight size={17} />}
              </button>

              {reserveMutation.isError && (
                <p className="form-error">{getReserveErrorMessage(reserveMutation.error)}</p>
              )}
            </>
          )}
        </aside>
      </div>
    </div>
  );
}

