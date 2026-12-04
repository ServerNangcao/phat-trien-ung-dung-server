import { useEffect, useRef, useState, type ChangeEvent, type DragEvent } from "react";
import { Link } from "react-router-dom";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  AlertTriangle,
  ArrowRight,
  Check,
  History,
  ImageUp,
  QrCode,
  Search,
  ShieldCheck,
  Ticket,
  X,
} from "lucide-react";
import type { Html5Qrcode } from "html5-qrcode";
import { ticketingApi } from "../../../api/service";
import type { CheckInScanResponse, CheckInStatus, UserSession } from "../../../api/types";
import { useSoundFeedback } from "../hooks/use-sound-feedback";

interface StaffCheckInPageProps {
  user: UserSession;
  logout: () => void;
}

interface ScanOutcome extends CheckInScanResponse {
  code: string;
}

interface ShiftHistoryItem {
  id: string;
  time: string;
  status: CheckInStatus;
  shortCode: string;
  ticketTypeName?: string | null;
}

const STORAGE_EVENT_KEY = "ticketing.staff.eventId";
const STORAGE_GATE_KEY = "ticketing.staff.gate";
const MAX_QR_FILE_BYTES = 5 * 1024 * 1024;
const ALLOWED_MIME_TYPES = new Set([
  "image/png",
  "image/jpeg",
  "image/webp",
  "image/svg+xml",
]);
const ALLOWED_EXTENSIONS = [".png", ".jpg", ".jpeg", ".webp", ".svg"];

function formatTimeDate(iso?: string | null): string | null {
  if (!iso) return null;
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return null;
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())} ${pad(date.getDate())}/${pad(date.getMonth() + 1)}/${date.getFullYear()}`;
}

function formatClock(date: Date): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

function shortenCode(code: string): string {
  if (code.length <= 18) return code;
  return `${code.slice(0, 10)}…${code.slice(-6)}`;
}

function isAllowedImageFile(file: File): boolean {
  if (ALLOWED_MIME_TYPES.has(file.type.toLowerCase())) return true;
  const lower = file.name.toLowerCase();
  return ALLOWED_EXTENSIONS.some((ext) => lower.endsWith(ext));
}

function isSvgFile(file: File): boolean {
  return file.type.toLowerCase() === "image/svg+xml" || file.name.toLowerCase().endsWith(".svg");
}

async function svgToPngFile(file: File): Promise<File> {
  const svgText = await file.text();
  const svgBlob = new Blob([svgText], { type: "image/svg+xml;charset=utf-8" });
  const objectUrl = URL.createObjectURL(svgBlob);

  try {
    const img = await new Promise<HTMLImageElement>((resolve, reject) => {
      const image = new Image();
      image.onload = () => resolve(image);
      image.onerror = () => reject(new Error("Không thể đọc nội dung ảnh SVG."));
      image.src = objectUrl;
    });

    const baseWidth = img.naturalWidth || 780;
    const baseHeight = img.naturalHeight || 250;
    const scale = 2;

    const canvas = document.createElement("canvas");
    canvas.width = baseWidth * scale;
    canvas.height = baseHeight * scale;

    const ctx = canvas.getContext("2d");
    if (!ctx) {
      throw new Error("Trình duyệt không hỗ trợ xử lý ảnh canvas.");
    }

    ctx.fillStyle = "#ffffff";
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.drawImage(img, 0, 0, canvas.width, canvas.height);

    const pngBlob = await new Promise<Blob>((resolve, reject) => {
      canvas.toBlob(
        (blob) => {
          if (blob) resolve(blob);
          else reject(new Error("Không thể chuyển đổi vé SVG sang ảnh PNG."));
        },
        "image/png",
      );
    });

    return new File([pngBlob], "ticket-qr.png", { type: "image/png" });
  } finally {
    URL.revokeObjectURL(objectUrl);
  }
}

export function StaffCheckInPage({ user, logout }: StaffCheckInPageProps) {
  const [selectedEventId, setSelectedEventId] = useState<string>(
    () => localStorage.getItem(STORAGE_EVENT_KEY) ?? "",
  );
  const [gate, setGate] = useState<string>(
    () => localStorage.getItem(STORAGE_GATE_KEY) ?? "",
  );
  const [result, setResult] = useState<ScanOutcome | null>(null);
  const [totalIssuedOverride, setTotalIssuedOverride] = useState<number | null>(null);
  const [manualCode, setManualCode] = useState("");
  const [cameraError, setCameraError] = useState("");
  const [scannerActive, setScannerActive] = useState(false);
  const [isDecodingFile, setIsDecodingFile] = useState(false);
  const [isDragging, setIsDragging] = useState(false);
  const [audioEnabled, setAudioEnabled] = useState(false);
  const [shiftHistory, setShiftHistory] = useState<ShiftHistoryItem[]>([]);

  const queryClient = useQueryClient();
  const scanner = useRef<Html5Qrcode | null>(null);
  const fileInputRef = useRef<HTMLInputElement | null>(null);
  const resumeTimer = useRef<number | null>(null);
  const lastCameraScanRef = useRef<{ code: string; at: number } | null>(null);
  const selectedEventIdRef = useRef(selectedEventId);
  const gateRef = useRef(gate);
  const { initAudio, closeAudio, playTone } = useSoundFeedback();

  selectedEventIdRef.current = selectedEventId;
  gateRef.current = gate;

  const clearResumeTimer = () => {
    if (resumeTimer.current !== null) {
      window.clearTimeout(resumeTimer.current);
      resumeTimer.current = null;
    }
  };

  const eventsQuery = useQuery({
    queryKey: ["checkin-events"],
    queryFn: ticketingApi.checkInEvents,
  });

  const events = eventsQuery.data ?? [];
  const selectedEvent = events.find((ev) => ev.id === selectedEventId) ?? null;

  useEffect(() => {
    if (!eventsQuery.isSuccess) return;
    if (events.length === 0) {
      setSelectedEventId("");
      localStorage.removeItem(STORAGE_EVENT_KEY);
      return;
    }

    const stored = localStorage.getItem(STORAGE_EVENT_KEY) ?? "";
    if (stored && events.some((ev) => ev.id === stored)) {
      if (selectedEventId !== stored) setSelectedEventId(stored);
      return;
    }

    if (events.length === 1) {
      setSelectedEventId(events[0].id);
      localStorage.setItem(STORAGE_EVENT_KEY, events[0].id);
    } else if (selectedEventId && !events.some((ev) => ev.id === selectedEventId)) {
      setSelectedEventId("");
      localStorage.removeItem(STORAGE_EVENT_KEY);
    }
  }, [eventsQuery.isSuccess, events, selectedEventId]);

  const countQuery = useQuery({
    queryKey: ["checkin-count", selectedEventId],
    queryFn: () => ticketingApi.checkInCount(selectedEventId),
    enabled: Boolean(selectedEventId),
    refetchInterval: 5_000,
  });

  const handleSelectEvent = (nextEventId: string) => {
    setSelectedEventId(nextEventId);
    setResult(null);
    setTotalIssuedOverride(null);
    setCameraError("");
    if (nextEventId) {
      localStorage.setItem(STORAGE_EVENT_KEY, nextEventId);
    } else {
      localStorage.removeItem(STORAGE_EVENT_KEY);
    }
  };

  const handleGateChange = (nextGate: string) => {
    setGate(nextGate);
    localStorage.setItem(STORAGE_GATE_KEY, nextGate);
  };

  const processCode = async (
    rawCode: string,
    options: { skipCooldown?: boolean } = {},
  ) => {
    const code = rawCode.trim();
    const activeEventId = selectedEventIdRef.current;
    if (!code || !activeEventId) return;

    if (!options.skipCooldown) {
      const now = Date.now();
      const prev = lastCameraScanRef.current;
      if (prev && prev.code === code && now - prev.at < 3_000) {
        return;
      }
      lastCameraScanRef.current = { code, at: now };
    }

    try {
      const response = await ticketingApi.checkIn(code, activeEventId, gateRef.current);
      setCameraError("");
      setResult({ ...response, code });
      if (typeof response.totalIssued === "number") {
        setTotalIssuedOverride(response.totalIssued);
      }
      queryClient.setQueryData(["checkin-count", activeEventId], response.count);

      setShiftHistory((prev) => [
        {
          id: `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
          time: formatClock(new Date()),
          status: response.status,
          shortCode: shortenCode(code),
          ticketTypeName: response.ticketTypeName,
        },
        ...prev.slice(0, 9),
      ]);

      if (audioEnabled) {
        playTone(response.status);
      }
    } catch (error) {
      setCameraError(error instanceof Error ? error.message : "Không thể xác thực mã vé.");
    }
  };

  useEffect(() => {
    return () => {
      clearResumeTimer();
      if (scanner.current?.isScanning) void scanner.current.stop();
      closeAudio();
    };
  }, []);

  const stopScanner = async () => {
    clearResumeTimer();
    if (scanner.current?.isScanning) await scanner.current.stop();
    setScannerActive(false);
  };

  const startScanner = async () => {
    if (!selectedEventId) return;
    setCameraError("");
    setAudioEnabled(true);
    try {
      const { Html5Qrcode } = await import("html5-qrcode");
      await initAudio();

      const nextScanner = new Html5Qrcode("qr-reader");
      scanner.current = nextScanner;

      await nextScanner.start(
        { facingMode: "environment" },
        { fps: 12, qrbox: { width: 250, height: 250 }, aspectRatio: 1 },
        (decoded) => {
          void nextScanner.pause(true);
          clearResumeTimer();
          void processCode(decoded, { skipCooldown: false }).finally(() => {
            resumeTimer.current = window.setTimeout(() => {
              if (scanner.current?.isScanning) scanner.current.resume();
            }, 1800);
          });
        },
        () => undefined,
      );
      setScannerActive(true);
    } catch (error) {
      setCameraError(
        error instanceof Error ? error.message : "Không thể mở camera. Hãy kiểm tra quyền truy cập.",
      );
    }
  };

  const handleImageFile = async (file: File) => {
    if (!selectedEventId) {
      setCameraError("Vui lòng chọn sự kiện trước khi quét ảnh vé.");
      return;
    }

    if (!isAllowedImageFile(file)) {
      setCameraError("Định dạng ảnh không được hỗ trợ. Vui lòng chọn PNG, JPEG, WEBP hoặc SVG.");
      return;
    }

    if (file.size > MAX_QR_FILE_BYTES) {
      setCameraError("Kích thước ảnh quá lớn (tối đa 5MB).");
      return;
    }

    setCameraError("");
    setIsDecodingFile(true);

    if (scannerActive) {
      await stopScanner();
    }

    let fileScanner: Html5Qrcode | null = null;
    try {
      const targetFile = isSvgFile(file) ? await svgToPngFile(file) : file;
      const { Html5Qrcode } = await import("html5-qrcode");
      fileScanner = new Html5Qrcode("qr-file-reader");
      const decoded = await fileScanner.scanFile(targetFile, false);
      await processCode(decoded, { skipCooldown: true });
    } catch {
      setCameraError("Không nhận diện được mã QR trong ảnh. Vui lòng chọn ảnh rõ hơn.");
    } finally {
      if (fileScanner) {
        try {
          fileScanner.clear();
        } catch {
          // Ignore cleanup errors on hidden container.
        }
      }
      setIsDecodingFile(false);
    }
  };

  const handleFileInputChange = (event: ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0];
    event.target.value = "";
    if (file) {
      void handleImageFile(file);
    }
  };

  const handleDrop = (event: DragEvent<HTMLDivElement>) => {
    event.preventDefault();
    setIsDragging(false);
    const file = event.dataTransfer.files?.[0];
    if (file) {
      void handleImageFile(file);
    }
  };

  const outcome = result?.status;
  const checkedInDisplay = selectedEventId
    ? (countQuery.data ?? selectedEvent?.checkedInCount ?? "—")
    : "—";
  const totalIssuedValue = selectedEventId
    ? (totalIssuedOverride ?? selectedEvent?.totalIssued ?? null)
    : null;
  const headerEyebrow = selectedEvent
    ? `${selectedEvent.title}${gate.trim() ? ` · ${gate.trim()}` : ""}`
    : "CHƯA CHỌN SỰ KIỆN";

  const usedAtFormatted = result?.status === "used" ? formatTimeDate(result.firstUsedAt) : null;

  const resultTitle =
    outcome === "valid"
      ? "VÉ HỢP LỆ"
      : outcome === "used"
        ? "VÉ ĐÃ ĐƯỢC SỬ DỤNG"
        : outcome === "cancelled"
          ? "VÉ ĐÃ BỊ HỦY"
          : outcome === "wrong_event"
            ? "VÉ THUỘC SỰ KIỆN KHÁC"
            : "KHÔNG TÌM THẤY VÉ";

  const resultDescription =
    outcome === "used"
      ? usedAtFormatted
        ? `Đã quét lúc ${usedAtFormatted}`
        : result?.message || "Mã vé này đã được check-in trước đó."
      : outcome === "wrong_event"
        ? result?.message || "Vé thuộc sự kiện khác"
        : result?.message ||
        (outcome === "valid"
          ? "Chúc bạn tham dự vui vẻ!"
          : outcome === "cancelled"
            ? "Vé đã bị hủy và không thể check-in."
            : "Kiểm tra lại mã hoặc liên hệ quản lý.");

  const noAssignedEvents = eventsQuery.isSuccess && events.length === 0;
  const canScan = Boolean(selectedEventId) && !isDecodingFile;

  return (
    <div className="staff-shell page-enter">
      <header className="staff-header">
        <Link to="/" className="brand">
          <span className="brand-mark">
            <Ticket size={20} />
          </span>
          <span>
            ticketing<span className="brand-dot">.</span>
          </span>
          <span className="staff-label">GATE</span>
        </Link>
        <div>
          <span className="staff-user">
            <span className="staff-live" />
            {user.name}
          </span>
          <Link to="/profile" className="btn-outline !px-3.5 !py-2">
            Hồ sơ
          </Link>
          <button className="btn-quiet" onClick={logout}>
            Đăng xuất
          </button>
        </div>
      </header>

      <div className="staff-content">
        <div className="staff-title-row">
          <div>
            <div className="eyebrow muted-eyebrow">{headerEyebrow}</div>
            <h1>
              Soát vé <em>nhanh gọn.</em>
            </h1>
            <p>Đưa mã QR vào khung hình, tải ảnh vé hoặc nhập mã thủ công.</p>
          </div>
          <div className="live-count">
            <span className="live-indicator" />
            <span>
              <b>
                {checkedInDisplay}
                {totalIssuedValue !== null ? ` / ${totalIssuedValue}` : ""}
              </b>
              <small>đã vào / tổng phát hành</small>
            </span>
            <div className="count-chart">▂▄▃▆▄▇▅█</div>
          </div>
        </div>

        <div className="staff-controls">
          <label className="staff-control-field">
            <span>Sự kiện</span>
            <select
              aria-label="Chọn sự kiện"
              value={selectedEventId}
              onChange={(event) => handleSelectEvent(event.target.value)}
              disabled={eventsQuery.isLoading || noAssignedEvents}
            >
              <option value="">
                {eventsQuery.isLoading
                  ? "Đang tải sự kiện..."
                  : noAssignedEvents
                    ? "Chưa có sự kiện được phân công"
                    : "-- Chọn sự kiện soát vé --"}
              </option>
              {events.map((ev) => (
                <option key={ev.id} value={ev.id}>
                  {ev.title}
                </option>
              ))}
            </select>
          </label>
          <label className="staff-control-field staff-gate-field">
            <span>Cổng soát vé</span>
            <input
              aria-label="Cổng soát vé"
              value={gate}
              onChange={(event) => handleGateChange(event.target.value)}
              placeholder="VD: Cổng A"
            />
          </label>
        </div>

        {noAssignedEvents && (
          <div className="alert-error camera-error">
            Bạn chưa được phân công sự kiện nào, liên hệ Ban tổ chức.
          </div>
        )}

        <div
          className={`scanner-frame ${outcome ? `scanner-${outcome}` : ""} ${isDragging ? "scanner-dragging" : ""}`}
          onDragOver={(event) => {
            event.preventDefault();
            if (canScan) setIsDragging(true);
          }}
          onDragLeave={() => setIsDragging(false)}
          onDrop={handleDrop}
          onClick={() => {
            if (!scannerActive && canScan) {
              fileInputRef.current?.click();
            }
          }}
        >
          <div id="qr-reader" className="qr-reader" />
          <div id="qr-file-reader" className="hidden" aria-hidden="true" />
          {!scannerActive && !result && (
            <div className="scanner-placeholder">
              <div className="scanner-crosshair">
                <QrCode size={42} />
              </div>
              <span>
                {isDecodingFile
                  ? "Đang đọc mã QR từ ảnh..."
                  : isDragging
                    ? "Thả ảnh vé vào đây để quét"
                    : "Khung quét QR"}
              </span>
              <small>
                {selectedEventId
                  ? "Bật camera hoặc kéo-thả / bấm vào khung để tải ảnh vé (PNG, JPG, WEBP, SVG)"
                  : "Hãy chọn sự kiện trước khi bắt đầu soát vé"}
              </small>
            </div>
          )}
          {result && (
            <div className={`scan-result ${outcome}`}>
              <span className="scan-result-icon">
                {outcome === "valid" ? (
                  <Check size={34} />
                ) : outcome === "used" || outcome === "cancelled" ? (
                  <X size={34} />
                ) : outcome === "wrong_event" ? (
                  <AlertTriangle size={32} />
                ) : (
                  <Search size={32} />
                )}
              </span>
              <b>{resultTitle}</b>
              {result.ticketTypeName && (
                <span className="scan-result-tier">Hạng vé: {result.ticketTypeName}</span>
              )}
              <span>{resultDescription}</span>
              <small>{result.code}</small>
            </div>
          )}
          <div className="scan-corner c1" />
          <div className="scan-corner c2" />
          <div className="scan-corner c3" />
          <div className="scan-corner c4" />
        </div>

        {isDecodingFile && (
          <div className="scanner-status-note">Đang đọc mã QR từ ảnh...</div>
        )}

        {cameraError && <div className="alert-error camera-error">{cameraError}</div>}

        <input
          ref={fileInputRef}
          type="file"
          accept="image/png,image/jpeg,image/webp,image/svg+xml"
          className="hidden"
          aria-label="Tải ảnh QR"
          onChange={handleFileInputChange}
        />

        <div className="scanner-actions">
          {scannerActive ? (
            <button type="button" className="btn-outline" onClick={() => void stopScanner()}>
              Tắt camera
            </button>
          ) : (
            <button
              type="button"
              className="btn-primary"
              disabled={!canScan}
              onClick={() => void startScanner()}
            >
              <QrCode size={17} /> Bật camera quét vé
            </button>
          )}
          <button
            type="button"
            className="btn-outline btn-upload-qr"
            disabled={!canScan}
            onClick={() => fileInputRef.current?.click()}
          >
            <ImageUp size={17} /> Tải ảnh QR
          </button>
          <span>hoặc</span>
          <form
            onSubmit={(event) => {
              event.preventDefault();
              void processCode(manualCode, { skipCooldown: true });
            }}
            className="manual-code"
          >
            <input
              value={manualCode}
              onChange={(event) => setManualCode(event.target.value)}
              placeholder="Nhập mã vé (TK-...)"
              aria-label="Mã vé"
              disabled={!canScan}
            />
            <button type="submit" aria-label="Xác thực mã" disabled={!canScan}>
              <ArrowRight size={17} />
            </button>
          </form>
        </div>

        {shiftHistory.length > 0 && (
          <section className="shift-history" aria-label="Lịch sử ca trực">
            <div className="shift-history-head">
              <History size={15} />
              <span>Lịch sử ca trực ({shiftHistory.length} lượt gần nhất)</span>
            </div>
            <ul className="shift-history-list">
              {shiftHistory.map((item) => (
                <li key={item.id} className="shift-history-item">
                  <span className="shift-history-time">{item.time}</span>
                  <span className={`shift-history-badge ${item.status}`}>
                    {item.status === "valid"
                      ? "Hợp lệ"
                      : item.status === "used"
                        ? "Đã dùng"
                        : item.status === "cancelled"
                          ? "Đã hủy"
                          : item.status === "wrong_event"
                            ? "Sai sự kiện"
                            : "Không hợp lệ"}
                  </span>
                  <code className="shift-history-code">{item.shortCode}</code>
                  {item.ticketTypeName && (
                    <span className="shift-history-tier">{item.ticketTypeName}</span>
                  )}
                </li>
              ))}
            </ul>
          </section>
        )}

        <div className="staff-tip">
          <ShieldCheck size={17} />
          <span>
            <b>Chỉ check-in một lần.</b> Vé sau khi xác thực sẽ không thể sử dụng lại.
          </span>
          <a href="mailto:hello@ticketing.vn">Cần hỗ trợ?</a>
        </div>
      </div>
    </div>
  );
}
