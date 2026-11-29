import axios from "axios";

export const isDemoMode = import.meta.env.VITE_DATA_MODE === "demo";

let inMemoryAccessToken: string | null = null;

export function getAccessToken(): string | null {
  return inMemoryAccessToken;
}

export function setAccessToken(token: string | null): void {
  inMemoryAccessToken = token;
}

export function clearStoredAuthArtifacts(): void {
  inMemoryAccessToken = null;
  localStorage.removeItem("ticketing.accessToken");
  localStorage.removeItem("ticketing.refreshToken");
}

export const apiClient = axios.create({
  baseURL: import.meta.env.VITE_API_URL ?? "http://localhost:8080",
  timeout: 12_000,
  withCredentials: true,
  headers: { "Content-Type": "application/json" },
});

apiClient.interceptors.request.use((config) => {
  const token = getAccessToken();
  if (token) config.headers.Authorization = `Bearer ${token}`;
  return config;
});

let refreshRequest: Promise<string | null> | null = null;
export function refreshAccessToken(): Promise<string | null> {
  refreshRequest ??= apiClient
    .post<{ accessToken: string }>("/api/identity/refresh", {})
    .then(({ data }) => {
      setAccessToken(data.accessToken);
      return data.accessToken;
    })
    .catch(() => {
      clearStoredAuthArtifacts();
      window.dispatchEvent(new Event("ticketing:session-expired"));
      return null;
    })
    .finally(() => {
      refreshRequest = null;
    });

  return refreshRequest;
}

apiClient.interceptors.response.use(
  (response) => response,
  async (error: unknown) => {
    if (!axios.isAxiosError(error) || !error.config || error.response?.status !== 401) {
      return Promise.reject(error);
    }

    const request = error.config;
    if (
      request.url?.includes("/identity/refresh") ||
      request.url?.includes("/auth/refresh") ||
      request.url?.includes("/identity/login") ||
      request.headers["x-refresh-retried"]
    ) {
      clearStoredAuthArtifacts();
      window.dispatchEvent(new Event("ticketing:session-expired"));
      return Promise.reject(error);
    }

    const accessToken = await refreshAccessToken();
    if (!accessToken) return Promise.reject(error);
    request.headers.Authorization = `Bearer ${accessToken}`;
    request.headers["x-refresh-retried"] = "true";
    return apiClient(request);
  },
);
