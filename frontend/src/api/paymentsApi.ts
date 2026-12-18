import { isAxiosError } from 'axios';
import http, { getAuthToken } from './client';
import { userIdFromToken } from '../utils/authToken';
import type { CreatePaymentResponse, PaymentStatusResponse } from '../types/api';

// YOOKASSA: добавлено 2026-09-27
/**
 * Платежи за тарифы. Сумма берётся на сервере из каталога планов, поэтому клиент присылает только
 * идентификатор плана (Go / Pro / Max / Ultra / TokenCoder) — подделать цену нельзя.
 */

const inFlight = new Map<string, Promise<CreatePaymentResponse>>();
export class CheckoutStorageError extends Error {}

/** Reserve locally, remember the order, then contact the merchant. Even a lost response after a
 * successful webhook must not turn a retry into a second purchase. Only an opaque ID is persisted. */
export function createPayment(plan: string): Promise<CreatePaymentResponse> {
  const owner = userIdFromToken(getAuthToken());
  if (!owner) return Promise.reject(new Error('Account is unavailable'));
  const storageKey = 'conexy:checkout:' + owner + ':' + plan.toLowerCase();
  const running = inFlight.get(storageKey);
  if (running) return running;
  const start = async () => {
    let paymentId: string | null;
    try { paymentId = window.localStorage.getItem(storageKey); }
    catch { throw new CheckoutStorageError(); }
    if (!paymentId) {
      const { data } = await http.post<{ paymentId: string }>('/payments/reserve', { plan });
      paymentId = data.paymentId;
      try { window.localStorage.setItem(storageKey, paymentId); }
      catch { throw new CheckoutStorageError(); } // no merchant call has happened
    }
    const forget = () => {
      try {
        if (window.localStorage.getItem(storageKey) === paymentId) window.localStorage.removeItem(storageKey);
      } catch { /* a stale reference is safe: the server always reopens the same order */ }
    };
    try {
      const { data } = await http.post<CreatePaymentResponse>('/payments', { plan, paymentId });
      forget();
      return data;
    } catch (error) {
      if (isAxiosError(error) && error.response?.status === 404) forget();
      throw error; // uncertain result: preserve the reference across reloads
    }
  };
  const task = start().finally(() => { inFlight.delete(storageKey); });
  inFlight.set(storageKey, task);
  return task;
}

/** Текущий статус своего платежа — для окна «платёж обрабатывается». */
export async function getPaymentStatus(paymentId: string): Promise<PaymentStatusResponse> {
  const { data } = await http.get<PaymentStatusResponse>(`/payments/${paymentId}`);
  return data;
}
