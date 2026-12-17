import http from 'k6/http';
import { check, sleep } from 'k6';
import { Counter, Rate } from 'k6/metrics';
import {
  BASE_URL,
  authHeaders,
  fakeIp,
  getTicketTypeSnapshot,
  provisionPerfEventAndTier,
  registerCustomers,
  verifyInventoryInvariant,
} from './lib/api.js';

const MAX_VUS = Number(__ENV.MAX_VUS || 50);
const TICKET_STOCK = Number(__ENV.TICKET_STOCK || 10000);

const serverErrors = new Counter('server_errors_5xx');
const checkoutSuccess = new Rate('checkout_success_rate');

export const options = {
  setupTimeout: '180s',
  teardownTimeout: '60s',
  scenarios: {
    checkout_load: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '20s', target: Math.min(20, MAX_VUS) },
        { duration: '60s', target: Math.min(40, MAX_VUS) },
        { duration: '60s', target: MAX_VUS },
        { duration: '15s', target: 0 },
      ],
      gracefulRampDown: '10s',
    },
  },
  thresholds: {
    server_errors_5xx: [{ threshold: 'count==0', abortOnFail: true, delayAbortEval: '15s' }],
    checkout_success_rate: ['rate>0.99'],
    'http_req_duration{step:list_types}': ['p(95)<500'],
    'http_req_duration{step:reserve}': ['p(95)<1000'],
    'http_req_duration{step:create_order}': ['p(95)<1000'],
    'http_req_duration{step:confirm_pay}': ['p(95)<1500'],
    'http_req_duration{step:my_tickets}': ['p(95)<800'],
  },
};

function recordIfServerError(res) {
  if (res.status >= 500 || res.status === 0) {
    serverErrors.add(1);
  }
}

export function setup() {
  const runTag = `${Date.now()}`;
  const provisioned = provisionPerfEventAndTier({
    runTag,
    name: 'Standard Sustained Tier',
    price: 250000,
    totalQuantity: TICKET_STOCK,
    maxPerOrder: 5,
  });

  const users = registerCustomers(MAX_VUS, runTag);

  return {
    runTag,
    eventId: provisioned.eventId,
    ticketTypeId: provisioned.ticketTypeId,
    ticketStock: TICKET_STOCK,
    users,
  };
}

export default function (data) {
  const buyer = data.users[(__VU - 1) % data.users.length];
  // Rotate X-Forwarded-For per iteration so sustained load measures backend throughput
  // rather than tripping the 15 req/min/IP reserve rate limit.
  const iterIp = fakeIp(10000 + __VU * 1000 + __ITER);
  const idempotencyKey = `load-${data.runTag}-${__VU}-${__ITER}`;

  const typesRes = http.get(`${BASE_URL}/api/events/${data.eventId}/ticket-types`, {
    headers: authHeaders(null, iterIp),
    tags: { step: 'list_types' },
  });
  recordIfServerError(typesRes);
  if (!check(typesRes, { 'list ticket types 200': (r) => r.status === 200 })) {
    checkoutSuccess.add(false);
    sleep(0.5);
    return;
  }

  sleep(0.3 + Math.random() * 0.4);

  const reserveRes = http.post(
    `${BASE_URL}/api/reservations`,
    JSON.stringify({
      eventId: data.eventId,
      ticketTypeId: data.ticketTypeId,
      quantity: 1,
    }),
    {
      headers: authHeaders(buyer.accessToken, iterIp, {
        'Idempotency-Key': idempotencyKey,
      }),
      tags: { step: 'reserve' },
    }
  );
  recordIfServerError(reserveRes);
  if (!check(reserveRes, { 'reserve 201': (r) => r.status === 201 })) {
    checkoutSuccess.add(false);
    sleep(0.5);
    return;
  }
  const reservationId = reserveRes.json().id;

  sleep(0.3 + Math.random() * 0.4);

  const orderRes = http.post(
    `${BASE_URL}/api/orders`,
    JSON.stringify({
      reservationId,
      name: buyer.fullName,
      email: buyer.email,
      phone: '0901234567',
    }),
    {
      headers: authHeaders(buyer.accessToken, iterIp),
      tags: { step: 'create_order' },
    }
  );
  recordIfServerError(orderRes);
  if (!check(orderRes, { 'create order 200': (r) => r.status === 200 })) {
    checkoutSuccess.add(false);
    sleep(0.5);
    return;
  }
  const orderId = orderRes.json().orderId;

  sleep(0.3 + Math.random() * 0.4);

  const confirmRes = http.post(
    `${BASE_URL}/api/orders/${orderId}/confirm-mock`,
    null,
    {
      headers: authHeaders(buyer.accessToken, iterIp),
      tags: { step: 'confirm_pay' },
    }
  );
  recordIfServerError(confirmRes);
  if (!check(confirmRes, { 'confirm mock pay 200': (r) => r.status === 200 })) {
    checkoutSuccess.add(false);
    sleep(0.5);
    return;
  }

  const mineRes = http.get(`${BASE_URL}/api/tickets/mine`, {
    headers: authHeaders(buyer.accessToken, iterIp),
    tags: { step: 'my_tickets' },
  });
  recordIfServerError(mineRes);
  const mineOk = check(mineRes, { 'get my tickets 200': (r) => r.status === 200 });

  checkoutSuccess.add(mineOk);
  sleep(0.5 + Math.random() * 0.5);
}

export function teardown(data) {
  const snapshot = getTicketTypeSnapshot(data.eventId, data.ticketTypeId);
  verifyInventoryInvariant('02-full-checkout-load', snapshot, data.ticketStock);
}
