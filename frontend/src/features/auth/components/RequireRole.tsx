
import type { ReactNode } from "react";
import { Navigate, useLocation } from "react-router-dom";
import type { UserSession } from "../../../api/types";

type AppRole = "customer" | "staff" | "organizer" | "admin";

interface RequireRoleProps {
  role: AppRole | AppRole[];
  user: UserSession | null;
  children: ReactNode;
}

export function RequireRole({ role, user, children }: RequireRoleProps) {
  const location = useLocation();
  const allowedRoles = Array.isArray(role) ? role : [role];
  if (!user || !allowedRoles.includes(user.role)) {
    return <Navigate to="/login" state={{ from: location }} replace />;
  }
  return <>{children}</>;
}

export function RequireAuth({ user, children }: { user: UserSession | null; children: ReactNode }) {
  const location = useLocation();
  if (!user) {
    return <Navigate to="/login" state={{ from: location }} replace />;
  }
  return <>{children}</>;
}
