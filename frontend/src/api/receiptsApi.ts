import http, { getAuthToken, type SessionBoundRequest } from './client';
import { userIdFromToken } from '../utils/authToken';

export type ReceiptStatus = 'awaiting' | 'contact_missing' | 'sending' | 'sent' | 'failed' | 'uncertain' | 'sent_manually';

export interface TaxReceipt {
  status: ReceiptStatus;
  officialUrl: string | null;
  email: string | null;
  emailAcceptedAt: string | null;
}

export interface PaymentHistoryItem {
  paymentId: string;
  amountRub: number;
  paidAt: string;
  planId: string;
  tier: string | null;
  kind: string;
  receipt: TaxReceipt | null;
}

export interface AdminReceipt extends Omit<PaymentHistoryItem, 'receipt'>, TaxReceipt {
  serviceName: string;
}

export interface ReceiptPage<T> {
  items: T[];
  total: number;
  page: number;
  pageSize: number;
}

export type ReceiptQueueMode = 'attention' | 'sent';

function forCurrentSession(signal?: AbortSignal): SessionBoundRequest {
  const expectedUserId = userIdFromToken(getAuthToken());
  if (!expectedUserId) throw new Error('Checkout account is unavailable');
  return { expectedUserId, signal };
}

function checkSession(session: SessionBoundRequest): void {
  if (userIdFromToken(getAuthToken()) !== session.expectedUserId)
    throw new Error('Checkout account changed');
}

const PAGE_SIZE = 20;
export async function getPaymentHistory(page: number, signal: AbortSignal): Promise<ReceiptPage<PaymentHistoryItem>> {
  const session = forCurrentSession(signal);
  const { data } = await http.get<ReceiptPage<PaymentHistoryItem>>('/payments/history', {
    ...session, params: { page, pageSize: PAGE_SIZE },
  });
  checkSession(session);
  return data;
}

export async function getAdminReceiptQueue(mode: ReceiptQueueMode, page: number, signal: AbortSignal): Promise<ReceiptPage<AdminReceipt>> {
  const session = forCurrentSession(signal);
  const { data } = await http.get<ReceiptPage<AdminReceipt>>('/admin/payment-receipts', {
    ...session, params: { mode, page, pageSize: PAGE_SIZE },
  });
  checkSession(session);
  return data;
}

export async function sendAdminReceipt(paymentId: string, officialUrl?: string): Promise<AdminReceipt> {
  return mutateAdminReceipt(paymentId, 'send', officialUrl ? { officialUrl } : {});
}

export async function confirmAdminReceiptSent(paymentId: string): Promise<AdminReceipt> {
  return mutateAdminReceipt(paymentId, 'confirm-sent', {});
}

async function mutateAdminReceipt(paymentId: string, action: 'send' | 'confirm-sent', body: { officialUrl?: string }): Promise<AdminReceipt> {
  const session = forCurrentSession();
  const { data } = await http.post<AdminReceipt>(
    `/admin/payment-receipts/${encodeURIComponent(paymentId)}/${action}`, body, session,
  );
  checkSession(session);
  if (data.paymentId !== paymentId) throw new Error('Payment changed');
  return data;
}

export function receiptErrorCode(err: unknown): string | undefined {
  const value = (err as { response?: { data?: { error?: unknown } } } | null)?.response?.data?.error;
  return typeof value === 'string' ? value : undefined;
}
