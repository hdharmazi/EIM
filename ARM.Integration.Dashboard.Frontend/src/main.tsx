import React from "react";
import ReactDOM from "react-dom/client";
import { QueryClientProvider } from "@tanstack/react-query";
import { RouterProvider } from "react-router-dom";
import { queryClient } from "@/lib/api";
import { ToastProvider } from "@/components/ui/toast";
import { router } from "@/router";
import "./index.css";

const IS_NEGOTIATE = import.meta.env.VITE_AUTH_MODE === "negotiate";

async function bootstrap() {
  if (IS_NEGOTIATE) {
    ReactDOM.createRoot(document.getElementById("root")!).render(
      <React.StrictMode>
        <QueryClientProvider client={queryClient}>
          <ToastProvider>
            <RouterProvider router={router} />
          </ToastProvider>
        </QueryClientProvider>
      </React.StrictMode>,
    );
    return;
  }

  const { msalInstance } = await import("@/auth/msal");
  const { MsalProvider } = await import("@azure/msal-react");
  await msalInstance.initialize();

  const redirectResult = await msalInstance.handleRedirectPromise();
  if (redirectResult?.account) {
    msalInstance.setActiveAccount(redirectResult.account);
  } else if (!msalInstance.getActiveAccount()) {
    const existing = msalInstance.getAllAccounts()[0];
    if (existing) msalInstance.setActiveAccount(existing);
  }

  if (!msalInstance.getActiveAccount()) {
    await msalInstance.loginRedirect();
    return;
  }

  ReactDOM.createRoot(document.getElementById("root")!).render(
    <React.StrictMode>
      <MsalProvider instance={msalInstance}>
        <QueryClientProvider client={queryClient}>
          <ToastProvider>
            <RouterProvider router={router} />
          </ToastProvider>
        </QueryClientProvider>
      </MsalProvider>
    </React.StrictMode>,
  );
}

void bootstrap();
