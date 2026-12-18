/** Trust only the official "Мой налог" receipt route, including links passed by an old API. */
export function officialReceiptUrl(value: unknown): string | null {
  if (typeof value !== 'string' || value.length > 256) return null;
  const text = value.trim();
  const match = /^https:\/\/lknpd\.nalog\.ru(\/api\/v1\/receipt\/[0-9]{12}\/[a-z\d][a-z\d_-]{5,127}\/print)\/?$/i.exec(text);
  return match && match[1].startsWith('/api/v1/receipt/') && match[1].endsWith('/print')
    ? `https://lknpd.nalog.ru${match[1]}` : null;
}

export function formatReceiptAmount(rubles: number, language: string): string {
  return new Intl.NumberFormat(language, {
    style: 'currency',
    currency: 'RUB',
    currencyDisplay: 'narrowSymbol',
    minimumFractionDigits: 0,
    maximumFractionDigits: 2,
  }).format(rubles);
}

export function formatReceiptDate(iso: string, language: string, moscow = false): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString(language, {
    dateStyle: 'medium',
    timeStyle: 'short',
    ...(moscow ? { timeZone: 'Europe/Moscow' } : {}),
  });
}
