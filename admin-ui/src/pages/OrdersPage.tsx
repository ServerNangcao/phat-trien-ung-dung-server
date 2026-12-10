import { useState, useCallback, useEffect } from "react";
import { ordersApi, type OrderDetail, type OrderSummary, type OrderStatus } from "../api";

const statusClass: Record<OrderStatus, string> = {
  Pending: "status pending",
  Paid: "status paid",
  RefundRequested: "status requested",
  Refunded: "status refunded",
  Cancelled: "status cancelled",
  PaidAfterExpiry: "status late",
};

const STATUSES: OrderStatus[] = ["Pending", "Paid", "RefundRequested", "Refunded", "Cancelled", "PaidAfterExpiry"];

export default function OrdersPage() {
  const [customerId, setCustomerId] = useState("");
  const [statusFilter, setStatusFilter] = useState<OrderStatus | "">("");
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  const [pageSize] = useState(20);
  const [orders, setOrders] = useState<OrderSummary[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [detail, setDetail] = useState<OrderDetail | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [loadingMore, setLoadingMore] = useState(false);

  const loadOrders = useCallback(async (pageNum: number, append = false) => {
    if (append) setLoadingMore(true);
    else setLoading(true);
    setError(null);
    try {
      const result = await ordersApi.listByCustomer(customerId.trim(), {
        status: statusFilter || undefined,
        search: search || undefined,
        page: pageNum,
        pageSize,
      });
      if (append) {
        setOrders((prev) => [...prev, ...result.items]);
      } else {
        setOrders(result.items);
      }
      setTotalCount(result.totalCount);
      setPage(pageNum);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
      if (!append) setOrders([]);
    } finally {
      setLoading(false);
      setLoadingMore(false);
    }
  }, [customerId, statusFilter, search, pageSize]);

  const loadDetail = useCallback(async (orderId: string) => {
    setError(null);
    try {
      setDetail(await ordersApi.detail(orderId));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, []);

  useEffect(() => {
    if (customerId.trim()) {
      void loadOrders(1, false);
    }
  }, [customerId, statusFilter, search, loadOrders]);

  const handleSearch = (e: React.FormEvent) => {
    e.preventDefault();
    void loadOrders(1, false);
  };

  const hasMore = orders.length < totalCount;

  return (
    <section>
      <h2>Order management</h2>
      <p className="hint">FR-13: look up a customer's orders, inspect items and payment state.</p>

      <form className="row" onSubmit={handleSearch}>
        <input
          type="text"
          placeholder="Customer ID (GUID)"
          value={customerId}
          onChange={(e) => setCustomerId(e.target.value)}
          required
        />
        <select
          value={statusFilter}
          onChange={(e) => setStatusFilter(e.target.value as OrderStatus | "")}
          style={{ minWidth: "140px" }}
        >
          <option value="">All statuses</option>
          {STATUSES.map((s) => (
            <option key={s} value={s}>{s}</option>
          ))}
        </select>
        <input
          type="text"
          placeholder="Search name/email"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          style={{ minWidth: "180px" }}
        />
        <button type="submit" disabled={loading}>
          {loading ? "Loading…" : "Search"}
        </button>
      </form>

      {error && <p className="error">{error}</p>}

      {orders.length > 0 && (
        <>
          <div className="row" style={{ marginBottom: "0.5rem" }}>
            <span>Showing {orders.length} of {totalCount} orders</span>
            {hasMore && (
              <button className="ghost" onClick={() => void loadOrders(page + 1, true)} disabled={loadingMore}>
                {loadingMore ? "Loading…" : "Load more"}
              </button>
            )}
          </div>

          <table>
            <thead>
              <tr>
                <th>Order</th>
                <th>Total (VND)</th>
                <th>Status</th>
                <th>Created</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {orders.map((o) => (
                <tr key={o.orderId}>
                  <td className="mono">{o.orderId.slice(0, 8)}…</td>
                  <td>{o.totalAmount.toLocaleString()}</td>
                  <td><span className={statusClass[o.status]}>{o.status}</span></td>
                  <td>{new Date(o.createdAt).toLocaleString()}</td>
                  <td>
                    <button onClick={() => void loadDetail(o.orderId)}>Detail</button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}

      {orders.length === 0 && customerId.trim() && !loading && (
        <p className="hint">No orders found for this customer{f statusFilter ? ` with status ${statusFilter}` : ""}{search ? ` matching "${search}"` : ""}.</p>
      )}

      {detail && (
        <div className="detail">
          <h3>Order {detail.orderId}</h3>
          <p>
            <span className={statusClass[detail.status]}>{detail.status}</span>{" "}
            — total <strong>{detail.totalAmount.toLocaleString()} VND</strong> — created{" "}
            {new Date(detail.createdAt).toLocaleString()}
          </p>
          <p className="hint">
            Reservation {detail.reservationId} · Customer {detail.customerId}
          </p>
          <table>
            <thead>
              <tr><th>Ticket type</th><th>Qty</th><th>Price</th><th>Subtotal</th></tr>
            </thead>
            <tbody>
              {detail.items.map((i) => (
                <tr key={i.ticketTypeId}>
                  <td className="mono">{i.ticketTypeId.slice(0, 8)}…</td>
                  <td>{i.quantity}</td>
                  <td>{i.price.toLocaleString()}</td>
                  <td>{i.subtotal.toLocaleString()}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}