export type OrderStatus =
  | "Pending"
  | "Paid"
  | "RefundRequested"
  | "Refunded"
  | "Cancelled"
  | "PaidAfterExpiry";

export interface OrderSummary {
  orderId: string;
  reservationId: string;
  totalAmount: number;
  status: OrderStatus;
  createdAt: string;
  customerName?: string;
  customerEmail?: string;
}

export interface OrderItem {
  ticketTypeId: string;
  quantity: number;
  price: number;
  subtotal: number;
}

export interface OrderDetail extends OrderSummary {
  customerId: string;
  items: OrderItem[];
  eventId?: string;
  eventTitle?: string;
  currency?: string;
  expiresAt?: string;
}

export interface Attendee {
  ticketId: string;
  orderId: string;
  customerId: string;
  ticketTypeId: string;
  ticketType: string;
  status: string;
  issuedAt: string;
}

export type RefundStatus = "Pending" | "Processed" | "Rejected";

export interface WebhookLogSummary {
  id: string;
  provider: string;
  txnRef: string;
  signatureValid: boolean;
  receivedAt: string;
  payloadLength: number;
}

export interface WebhookLogDetail extends Omit<WebhookLogSummary, "payloadLength"> {
  payload: string;
}

export interface OrderPage {
  items: OrderSummary[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
}

export interface WebhookLogPage {
  items: WebhookLogSummary[];
  nextCursor: string | null;
  hasMore: boolean;
}

export interface RefundRequest {
  id: string;
  orderId: string;
  reason: string;
  status: RefundStatus;
  createdAt: string;
  processedAt: string | null;
  processedNote?: string | null;
}

const API_BASE = import.meta.env.VITE_ORDERS_API ?? "http://localhost:5001";

function getHeaders(): Record<string, string> {
  const headers: Record<string, string> = {};
  const bearer = typeof localStorage !== "undefined" ? localStorage.getItem("token") : null;
  if (bearer) {
    headers["Authorization"] = `Bearer ${bearer}`;
  }
  return headers;
}

async function get<T>(path: string): Promise<T> {
  const response = await fetch(`${API_BASE}${path}`, {
    headers: getHeaders(),
  });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.message ?? body?.error ?? `Request failed: ${response.status}`);
  }
  return response.json() as Promise<T>;
}

async function post<T>(path: string, body: unknown): Promise<T> {
  const response = await fetch(`${API_BASE}${path}`, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      ...getHeaders(),
    },
    body: JSON.stringify(body),
  });
  if (!response.ok) {
    const payload = await response.json().catch(() => null);
    throw new Error(payload?.message ?? payload?.error ?? `Request failed: ${response.status}`);
  }
  return response.json() as Promise<T>;
}

export const ordersApi = {
  listByCustomer: (customerId: string, opts?: { status?: string; search?: string; page?: number; pageSize?: number }) => {
    const params = new URLSearchParams();
    if (opts?.status) params.set("status", opts.status);
    if (opts?.search) params.set("search", opts.search);
    if (opts?.page) params.set("page", String(opts.page));
    if (opts?.pageSize) params.set("pageSize", String(opts.pageSize));
    const qs = params.toString();
    return get<OrderPage>(`/api/orders/customer/${encodeURIComponent(customerId)}${qs ? `?${qs}` : ""}`);
  },

  detail: (orderId: string) => get<OrderDetail>(`/api/orders/${encodeURIComponent(orderId)}`),

  attendees: (eventId: string) =>
    get<Attendee[]>(`/api/orders/events/${encodeURIComponent(eventId)}/attendees`),

  listRefunds: (status?: string) =>
    get<RefundRequest[]>(`/api/orders/refunds${status ? `?status=${encodeURIComponent(status)}` : ""}`),

  processRefund: (refundRequestId: string, approve: boolean, adminNote?: string) =>
    post<{ refundRequestId: string }>(`/api/orders/refunds/${encodeURIComponent(refundRequestId)}/process`, {
      approve,
      adminNote,
    }),
};

export const webhooksApi = {
  list: (opts?: { provider?: string; limit?: number; cursor?: string }) => {
    const params = new URLSearchParams();
    if (opts?.provider) params.set("provider", opts.provider);
    if (opts?.limit) params.set("limit", String(opts.limit));
    if (opts?.cursor) params.set("cursor", opts.cursor);
    const qs = params.toString();
    return get<WebhookLogPage>(`/api/payments/admin/webhooks${qs ? `?${qs}` : ""}`);
  },

  detail: (id: string) => get<WebhookLogDetail>(`/api/payments/admin/webhooks/${encodeURIComponent(id)}`),
};
