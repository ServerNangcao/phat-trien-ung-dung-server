import { Fragment, useCallback, useEffect, useState } from "react";
import { webhooksApi, type WebhookLogDetail, type WebhookLogSummary } from "../api";

const providers = ["", "VNPAY", "MOMO"] as const;
const LIMIT = 100;

export default function WebhookLogsPage() {
  const [provider, setProvider] = useState<string>("");
  const [logs, setLogs] = useState<WebhookLogSummary[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const [expanded, setExpanded] = useState<string | null>(null);
  const [detail, setDetail] = useState<WebhookLogDetail | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);

  const load = useCallback(async () => {
    setLoading(true);
    setError(null);
    setExpanded(null);
    setDetail(null);
    setDetailError(null);
    try {
      setLogs(await webhooksApi.list({ provider: provider || undefined, limit: LIMIT }));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setLoading(false);
    }
  }, [provider]);

  useEffect(() => {
    void load();
  }, [load]);

  async function toggle(id: string) {
    if (expanded === id) {
      setExpanded(null);
      setDetail(null);
      return;
    }
    setExpanded(id);
    setDetail(null);
    setDetailError(null);
    try {
      setDetail(await webhooksApi.detail(id));
    } catch (e) {
      setDetailError(e instanceof Error ? e.message : String(e));
    }
  }

  function formatPayload(payload: string): string {
    try {
      return JSON.stringify(JSON.parse(payload), null, 2);
    } catch {
      return payload;
    }
  }

  const sigStats = logs.reduce(
    (acc, w) => {
      acc.total += 1;
      if (w.signatureValid) acc.valid += 1;
      else acc.invalid += 1;
      return acc;
    },
    { total: 0, valid: 0, invalid: 0 },
  );

  return (
    <section>
      <h2>Payment webhook logs</h2>
      <p className="hint">
        Raw IPN callbacks from VNPay and MoMo, kept for reconciliation.
        {sigStats.total > 0 && (
          <> Signature check: <strong>{sigStats.valid}</strong> valid, <strong>{sigStats.invalid}</strong> invalid of {sigStats.total}.</>
        )}
      </p>

      <div className="row">
        {providers.map((p) => (
          <button
            key={p || "all"}
            className={provider === p ? "active" : ""}
            onClick={() => setProvider(p)}
          >
            {p === "" ? "All" : p}
          </button>
        ))}
        <button className="ghost" onClick={() => void load()} disabled={loading}>
          Refresh
        </button>
      </div>

      {error && <p className="error">{error}</p>}

      <table>
        <thead>
          <tr>
            <th>Provider</th>
            <th>TxnRef</th>
            <th>Signature</th>
            <th>Payload</th>
            <th>Received at</th>
            <th></th>
          </tr>
        </thead>
        <tbody>
          {logs.map((w) => (
            <Fragment key={w.id}>
              <tr>
                <td>
                  <span className={`status ${w.provider === "VNPAY" ? "requested" : "refunded"}`}>{w.provider}</span>
                </td>
                <td className="mono">{w.txnRef}</td>
                <td>
                  <span className={`status ${w.signatureValid ? "refunded" : "cancelled"}`}>
                    {w.signatureValid ? "Valid" : "Invalid"}
                  </span>
                </td>
                <td>{w.payloadLength} bytes</td>
                <td>{new Date(w.receivedAt).toLocaleString()}</td>
                <td>
                  <button className="ghost" onClick={() => void toggle(w.id)}>
                    {expanded === w.id ? "Hide payload" : "View payload"}
                  </button>
                </td>
              </tr>
              {expanded === w.id && (
                <tr key={`${w.id}-payload`}>
                  <td colSpan={5}>
                    {detailError ? (
                      <p className="error">{detailError}</p>
                    ) : detail ? (
                      <pre className="payload">{formatPayload(detail.payload)}</pre>
                    ) : (
                      <span className="hint">Loading payload…</span>
                    )}
                  </td>
                </tr>
              )}
            </Fragment>
          ))}
          {logs.length === 0 && !loading && (
            <tr>
              <td colSpan={6}>No webhook logs found{provider ? ` for ${provider}` : ""}.</td>
            </tr>
          )}
        </tbody>
      </table>
    </section>
  );
}
