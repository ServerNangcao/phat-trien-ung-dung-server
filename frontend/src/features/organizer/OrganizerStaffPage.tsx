import { useEffect, useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import axios from "axios";
import { Trash2, UserPlus } from "lucide-react";
import { ticketingApi } from "../../api/service";
import { StatusBadge } from "../../components/ui/StatusBadge";
import { OrganizerLayout } from "./OrganizerLayout";

function extractAssignErrorMessage(error: unknown): string {
  let status: number | undefined;
  let serverMessage: string | undefined;

  if (axios.isAxiosError(error)) {
    status = error.response?.status;
    const payload = error.response?.data as { error?: string; message?: string } | undefined;
    serverMessage = payload?.error ?? payload?.message;
  } else if (error instanceof Error) {
    const withStatus = error as Error & { status?: number };
    status = withStatus.status;
    serverMessage = error.message;
  }

  if (status === 404) {
    return serverMessage || "Không tìm thấy người dùng với email này.";
  }
  if (status === 422) {
    return serverMessage || "Tài khoản phải đang hoạt động và có vai trò Staff.";
  }
  if (status === 409) {
    return serverMessage || "Không thể phân công nhân viên cho sự kiện đã hủy hoặc đã kết thúc.";
  }
  if (status === 403) {
    return serverMessage || "Bạn không có quyền phân công nhân viên cho sự kiện này.";
  }
  return serverMessage || "Không thể phân công nhân viên soát vé. Vui lòng thử lại.";
}

export function OrganizerStaffPage() {
  const queryClient = useQueryClient();
  const [selectedEventId, setSelectedEventId] = useState("");
  const [email, setEmail] = useState("");
  const [feedback, setFeedback] = useState<{ type: "success" | "error"; message: string } | null>(null);

  const eventsQuery = useQuery({
    queryKey: ["organizer", "events"],
    queryFn: () => ticketingApi.organizer.getMyEvents(),
  });

  const events = eventsQuery.data ?? [];

  useEffect(() => {
    if (events.length === 0) {
      setSelectedEventId("");
      return;
    }
    if (!selectedEventId || !events.some((ev) => ev.id === selectedEventId)) {
      const preferred = events.find((ev) => ev.status === "OnSale" || ev.status === "Published") ?? events[0];
      setSelectedEventId(preferred.id);
    }
  }, [events, selectedEventId]);

  const selectedEvent = events.find((ev) => ev.id === selectedEventId) ?? null;
  const isEventClosed =
    selectedEvent?.status === "Cancelled" || selectedEvent?.status === "Ended";

  const staffQuery = useQuery({
    queryKey: ["organizer", "event-staff", selectedEventId],
    queryFn: () => ticketingApi.organizer.getEventStaff(selectedEventId),
    enabled: Boolean(selectedEventId),
  });

  const assignMutation = useMutation({
    mutationFn: ({ eventId, staffEmail }: { eventId: string; staffEmail: string }) =>
      ticketingApi.organizer.assignStaff(eventId, staffEmail),
    onSuccess: () => {
      setEmail("");
      setFeedback({ type: "success", message: "Đã phân công nhân viên soát vé cho sự kiện." });
      void queryClient.invalidateQueries({ queryKey: ["organizer", "event-staff", selectedEventId] });
    },
    onError: (error) => {
      setFeedback({ type: "error", message: extractAssignErrorMessage(error) });
    },
  });

  const unassignMutation = useMutation({
    mutationFn: ({ eventId, staffId }: { eventId: string; staffId: string }) =>
      ticketingApi.organizer.unassignStaff(eventId, staffId),
    onSuccess: () => {
      setFeedback({ type: "success", message: "Đã gỡ nhân viên soát vé khỏi sự kiện." });
      void queryClient.invalidateQueries({ queryKey: ["organizer", "event-staff", selectedEventId] });
    },
    onError: (error) => {
      setFeedback({ type: "error", message: extractAssignErrorMessage(error) });
    },
  });

  const handleAssignSubmit = (event: FormEvent) => {
    event.preventDefault();
    const trimmed = email.trim();
    if (!selectedEventId || !trimmed) return;
    setFeedback(null);
    assignMutation.mutate({ eventId: selectedEventId, staffEmail: trimmed });
  };

  const assignedStaff = staffQuery.data ?? [];

  return (
    <OrganizerLayout
      title="Nhân viên soát vé"
      subtitle="Phân công tài khoản có vai trò Staff theo email cho từng sự kiện để kiểm soát vé tại cổng."
    >
      {eventsQuery.isError && (
        <div className="mb-5 rounded-2xl border border-rose-200 bg-rose-50 px-5 py-4 text-sm text-rose-700">
          Không thể tải danh sách sự kiện của bạn.
        </div>
      )}

      <div className="mb-6 grid gap-5 rounded-2xl border border-slate-200 bg-white p-5 text-[#182226] md:grid-cols-[minmax(0,1fr)_minmax(0,1.2fr)]">
        <label className="grid gap-1.5">
          <span className="text-xs font-bold uppercase tracking-wider text-[#526066]">
            Chọn sự kiện
          </span>
          <select
            aria-label="Chọn sự kiện quản lý nhân viên"
            value={selectedEventId}
            onChange={(event) => {
              setSelectedEventId(event.target.value);
              setFeedback(null);
            }}
            disabled={eventsQuery.isLoading || events.length === 0}
            className="h-11 rounded-xl border border-slate-200 bg-white px-3.5 text-sm font-medium text-[#182226] outline-none focus:border-[#F05B45] disabled:opacity-60"
          >
            {events.length === 0 ? (
              <option value="">
                {eventsQuery.isLoading ? "Đang tải sự kiện..." : "Chưa có sự kiện nào"}
              </option>
            ) : (
              events.map((ev) => (
                <option key={ev.id} value={ev.id}>
                  {ev.title} ({ev.status})
                </option>
              ))
            )}
          </select>
        </label>

        <form onSubmit={handleAssignSubmit} className="grid gap-1.5">
          <span className="text-xs font-bold uppercase tracking-wider text-[#526066]">
            Thêm theo email
          </span>
          <div className="flex flex-wrap gap-2.5 sm:flex-nowrap">
            <input
              type="email"
              aria-label="Email nhân viên soát vé"
              placeholder="nhanvien@ticketing.vn"
              value={email}
              onChange={(event) => setEmail(event.target.value)}
              disabled={!selectedEventId || isEventClosed || assignMutation.isPending}
              required
              className="h-11 flex-1 min-w-[200px] rounded-xl border border-slate-200 bg-white px-3.5 text-sm text-[#182226] placeholder:text-[#7A8494] outline-none focus:border-[#F05B45] disabled:bg-slate-50"
            />
            <button
              type="submit"
              disabled={!selectedEventId || isEventClosed || !email.trim() || assignMutation.isPending}
              className="inline-flex h-11 items-center justify-center gap-2 rounded-xl bg-[#F05B45] px-4 text-sm font-semibold text-white transition-colors hover:bg-[#d94735] disabled:cursor-not-allowed disabled:opacity-50"
            >
              <UserPlus size={16} />
              <span>{assignMutation.isPending ? "Đang thêm..." : "Thêm nhân viên"}</span>
            </button>
          </div>
          {isEventClosed && (
            <p className="text-xs text-amber-700">
              Sự kiện đã kết thúc hoặc đã hủy — không thể phân công thêm nhân viên mới.
            </p>
          )}
        </form>
      </div>

      {feedback && (
        <div
          role={feedback.type === "error" ? "alert" : "status"}
          className={`mb-5 rounded-2xl border px-5 py-3.5 text-sm font-medium ${
            feedback.type === "error"
              ? "border-rose-200 bg-rose-50 text-rose-700"
              : "border-emerald-200 bg-emerald-50 text-emerald-800"
          }`}
        >
          {feedback.message}
        </div>
      )}

      <div className="overflow-x-auto rounded-2xl border border-slate-200 bg-white text-[#182226]">
        {!selectedEventId ? (
          <div className="p-10 text-center text-sm text-[#526066]">
            Hãy tạo hoặc chọn một sự kiện để quản lý nhân viên soát vé.
          </div>
        ) : staffQuery.isLoading ? (
          <div className="p-8 text-center text-sm text-[#526066]">
            Đang tải danh sách nhân viên soát vé...
          </div>
        ) : staffQuery.isError ? (
          <div className="p-8 text-center text-sm text-rose-700">
            Không thể tải danh sách nhân viên soát vé cho sự kiện này.
          </div>
        ) : assignedStaff.length === 0 ? (
          <div className="p-10 text-center text-sm text-[#526066]">
            Sự kiện này chưa được phân công nhân viên soát vé nào.
          </div>
        ) : (
          <table className="w-full min-w-[600px] text-left text-sm">
            <thead className="border-b border-slate-200 bg-slate-50 text-xs font-bold uppercase tracking-wider text-[#526066]">
              <tr>
                <th className="px-5 py-3.5">Họ và tên</th>
                <th className="px-5 py-3.5">Email</th>
                <th className="px-5 py-3.5">Trạng thái</th>
                <th className="px-5 py-3.5 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-200 bg-white">
              {assignedStaff.map((staff) => (
                <tr key={staff.staffId} className="hover:bg-slate-50">
                  <td className="px-5 py-4 font-semibold text-[#182226]">
                    {staff.fullName || "Nhân viên soát vé"}
                  </td>
                  <td className="px-5 py-4 text-[#526066]">{staff.email}</td>
                  <td className="px-5 py-4">
                    <StatusBadge tone={staff.isActive ? "success" : "danger"}>
                      {staff.isActive ? "Hoạt động" : "Đã khóa"}
                    </StatusBadge>
                  </td>
                  <td className="px-5 py-4 text-right">
                    <button
                      type="button"
                      disabled={unassignMutation.isPending}
                      onClick={() => {
                        setFeedback(null);
                        unassignMutation.mutate({
                          eventId: selectedEventId,
                          staffId: staff.staffId,
                        });
                      }}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-rose-200 bg-white px-3 py-1.5 text-xs font-semibold text-rose-700 transition-colors hover:border-rose-300 hover:bg-rose-50 disabled:opacity-50"
                    >
                      <Trash2 size={14} />
                      <span>Gỡ</span>
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </OrganizerLayout>
  );
}
