import { isAxiosError } from 'axios';
import http, { getAuthToken, type SessionBoundRequest } from './client';
import { isPlayConsumptionOnly } from '../utils/mobile';
import { userIdFromToken } from '../utils/authToken';
import type { CreatePaymentResponse, PaymentStatusResponse } from '../types/api';

// YOOKASSA: добавлено 2026-09-27
/**
 * Платежи за тарифы. Сумма берётся на сервере из каталога планов, поэтому клиент присылает только
 * идентификатор плана (Go / Pro / Max / Ultra / TokenCoder) — подделать цену нельзя.
 */

const inFlight = new Map<string, Promise<CreatePaymentResponse>>();
const isOrderId = (id: unknown): id is string =>
  typeof id === 'string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(id);
const keyFor = (owner: string, plan: string) => {
  const name = plan.trim().toLowerCase();
  return 'conexy:checkout:' + owner + ':' + (name === 'promax' ? 'max' : name);
};
export class CheckoutReferenceError extends Error {
  constructor(readonly paymentId: string) { super('Checkout needs reconciliation'); }
}

export class CheckoutStorageError extends Error {}

/** Reserve locally, remember the order, then contact the merchant. Even a lost response after a
 * successful webhook must not turn a retry into a second purchase. Only an opaque ID is persisted. */
export function createPayment(plan: string, receiptEmail?: string): Promise<CreatePaymentResponse> {
  if (isPlayConsumptionOnly()) return Promise.reject(new Error('In-app checkout is not available in this edition'));
  const owner = userIdFromToken(getAuthToken());
  if (!owner) return Promise.reject(new Error('Account is unavailable'));
  const storageKey = keyFor(owner, plan);
  const session: SessionBoundRequest = { expectedUserId: owner };
  const running = inFlight.get(storageKey);
  if (running) return running;
  const start = async () => {
    let paymentId: string | null;
    try { paymentId = window.localStorage.getItem(storageKey); }
    catch { throw new CheckoutStorageError(); }
    if (paymentId && !isOrderId(paymentId)) throw new CheckoutStorageError();
    if (!paymentId) {
      const { data } = await http.post<{ paymentId: string }>('/payments/reserve', {
        plan,
        ...(receiptEmail !== undefined ? { receiptEmail: receiptEmail.trim() } : {}),
      }, session);
      if (!isOrderId(data?.paymentId)) throw new Error('Checkout reservation is unavailable');
      paymentId = data.paymentId;
      try { window.localStorage.setItem(storageKey, paymentId); }
      catch { throw new CheckoutStorageError(); } // no merchant call has happened
    }
    if (userIdFromToken(getAuthToken()) !== owner) throw new Error('Checkout account changed');
    try {
      const { data } = await http.post<CreatePaymentResponse>('/payments', { plan, paymentId }, session);
      if (userIdFromToken(getAuthToken()) !== owner) throw new Error('Checkout account changed');
      // Even a pending redirect may succeed later; opening/closing it, reloading the app, or
      // receiving an HTTP response is NOT the buyer seeing the final receipt. Keep the ID.
      return data;
    } catch (error) {
      if (isAxiosError(error) && error.response?.status === 404) throw new CheckoutReferenceError(paymentId);
      throw error; // uncertain result: preserve the reference across reloads
    }
  };
  const task = start().finally(() => { inFlight.delete(storageKey); });
  inFlight.set(storageKey, task);
  return task;
}

/** Текущий статус своего платежа — для окна «платёж обрабатывается». */
export async function getPaymentStatus(paymentId: string, signal?: AbortSignal): Promise<PaymentStatusResponse> {
  const owner = userIdFromToken(getAuthToken());
  if (!owner) throw new Error('Checkout account is unavailable');
  const session: SessionBoundRequest = { expectedUserId: owner, signal };
  const { data } = await http.get<PaymentStatusResponse>(`/payments/${encodeURIComponent(paymentId)}`, session);
  if (userIdFromToken(getAuthToken()) !== owner || data.paymentId !== paymentId) throw new Error('Checkout account or receipt changed');
  return data;
}

// Called only by the mounted receipt after its terminal status has rendered. Do not clear another
// tab's newer order, a differently signed-in customer's marker, or a pending/manual-review order.
export function sawTerminalCheckout(payment: PaymentStatusResponse): void {
  if (payment.status !== 'succeeded' && payment.status !== 'canceled') return;
  const owner = userIdFromToken(getAuthToken());
  if (!owner) return;
  const key = keyFor(owner, payment.planId);
  try {
    if (window.localStorage.getItem(key) === payment.paymentId) window.localStorage.removeItem(key);
  } catch { /* Reopening an old ID is safe. */ }
}
