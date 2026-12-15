// Deterministic in-memory seed data. Base date 2026-01-01; no randomness anywhere.

export interface Customer {
  readonly id: number;
  readonly name: string;
  readonly region: string;
  readonly owner: string;
  readonly since: string;
}

export interface InvoiceLine {
  readonly description: string;
  readonly quantity: number;
  readonly unitPrice: number;
}

export interface Invoice {
  readonly id: number;
  readonly customerId: number;
  readonly issuedOn: string;
  readonly lines: readonly InvoiceLine[];
}

export interface Activity {
  readonly customerId: number;
  readonly on: string;
  readonly text: string;
}

export interface RevenueRow {
  readonly key: string;
  readonly last7: number;
  readonly last30: number;
  readonly last90: number;
}

export interface Store {
  readonly customers: readonly Customer[];
  readonly invoices: readonly Invoice[];
  readonly activities: readonly Activity[];
  readonly nextInvoiceId: number;
}

const NAMES = [
  'Acme', 'Globex', 'Initech', 'Umbrella', 'Hooli', 'Stark Industries', 'Wayne Enterprises', 'Wonka Industries',
  'Soylent', 'Cyberdyne', 'Tyrell', 'Vandelay Industries', 'Pied Piper', 'Massive Dynamic', 'Oscorp', 'Aperture',
  'Black Mesa', 'Gringotts', 'Monarch', 'Dunder Mifflin',
] as const;
const REGIONS = ['North', 'South', 'East', 'West'] as const;
const REPS = ['Asha Rao', 'Ben Cole', 'Chen Li', 'Dana Ortiz'] as const;

/** Date string `days` after 2026-01-01 (UTC). */
export function dayFrom(days: number): string {
  return new Date(Date.UTC(2026, 0, 1 + days)).toISOString().slice(0, 10);
}

export function seed(): Store {
  const customers = NAMES.map((name, i) => ({
    id: i + 1,
    name,
    region: REGIONS[i % REGIONS.length] ?? 'North',
    owner: REPS[i % REPS.length] ?? 'Asha Rao',
    since: dayFrom(i * 3),
  }));
  const invoices = customers.slice(0, 10).map((c, i) => ({
    id: 1001 + i,
    customerId: c.id,
    issuedOn: dayFrom(10 + i),
    lines: [{ description: 'Subscription', quantity: 1 + (i % 3), unitPrice: 1200 + i * 100 }],
  }));
  const activities = customers.flatMap((c) => [
    { customerId: c.id, on: dayFrom(c.id), text: `Account created for ${c.name}` },
    { customerId: c.id, on: dayFrom(c.id + 5), text: 'Onboarding call completed' },
  ]);
  return { customers, invoices, activities, nextInvoiceId: 1001 + invoices.length };
}

export function invoiceTotal(invoice: Invoice): number {
  return invoice.lines.reduce((sum, l) => sum + l.quantity * l.unitPrice, 0);
}

export function searchCustomers(store: Store, query: string): readonly Customer[] {
  const q = query.trim().toLowerCase();
  return q ? store.customers.filter((c) => c.name.toLowerCase().includes(q)) : store.customers;
}

export function addInvoice(store: Store, customerId: number, lines: readonly InvoiceLine[]): [Store, Invoice] {
  const invoice: Invoice = { id: store.nextInvoiceId, customerId, issuedOn: dayFrom(14), lines };
  return [{ ...store, invoices: [...store.invoices, invoice], nextInvoiceId: store.nextInvoiceId + 1 }, invoice];
}

function revenueFor(seedValue: number): RevenueRow['last30'] {
  return 10_000 + seedValue * 1_250;
}

export function revenueBy(kind: 'region' | 'rep'): readonly RevenueRow[] {
  const keys: readonly string[] = kind === 'region' ? REGIONS : REPS;
  return keys.map((key, i) => ({
    key,
    last7: Math.round(revenueFor(i) / 4),
    last30: revenueFor(i),
    last90: revenueFor(i) * 3,
  }));
}

export const KPIS = [
  { id: 'revenue', label: 'Revenue (30 days)', value: '$51,000' },
  { id: 'customers', label: 'Active customers', value: '20' },
  { id: 'invoices', label: 'Open invoices', value: '10' },
  { id: 'nps', label: 'NPS', value: '47' },
] as const;
