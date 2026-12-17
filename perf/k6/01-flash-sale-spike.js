import http from 'k6/http';
import { check, fail } from 'k6';
import { Counter } from 'k6/metrics';
import {
  BASE_URL,
  authHeaders,
  getTicketTypeSnapshot,
  provisionPerfEventAndTier,
  registerCustomers,
  verifyInventoryInvariant,
} from './lib/api.js';

const TICKET_STOCK = Number(__ENV.TICKET_STOCK || 100);
const BUYERS = Number(__ENV.BUYERS || 200);
const FLASH_P95_MS = Number(__ENV.FLASH_P95_MS || 5000);
const EXPECTED_CREATED = Math.min(BUYERS, TICKET_STOCK);
const EXPECTED_SOLD_OUT = Math.max(0, BUYERS - TICKET_STOCK);

const reserveCreated = new Counter('reserve_created_201');
const reserveSoldOut = new Counter('reserve_sold_out_409');
const reserveRateLimited = new Counter('reserve_rate_limited_429');
const reserveServerError = new Counter('reserve_server_error_5xx');
const reserveUnexpected = new Counter('reserve_unexpected');

export const options = {
  setupTimeout: '180s',
  teardownTimeout: '60s',
  scenarios: {
    flash_sale: {
      executor: 'per-vu-iterations',
      vus: BUYERS,
      iterations: 1,
      maxDuration: '60s',
    },
  },
  thresholds: {
    reserve_server_error_5xx: [{ threshold: 'count==0', abortOnFail: true, delayAbortEval: '5s' }],
    reserve_rate_limited_429: ['count==0'],
    reserve_unexpected: ['count==0'],
    reserve_created_201: [`count==${EXPECTED_CREATED}`],
    reserve_sold_out_409: [`count==${EXPECTED_SOLD_OUT}`],
    http_req_duration: [`p(95)<${FLASH_P95_MS}`],
  },
};

export function setup() {
  const runTag = `${Date.now()}`;
  const provisioned = provisionPerfEventAndTier({
    runTag,
    name: 'Flash Sale Tier',
    price: 350000,
    totalQuantity: TICKET_STOCK,
    maxPerOrder: 5,
  });

  const users = registerCustomers(BUYERS, runTag);

  return {
    runTag,
    eventId: provisioned.eventId,
    ticketTypeId: provisioned.ticketTypeId,
    ticketStock: TICKET_STOCK,
    users,
  };
}

export default function (data) {
  const buyer = data.users[__VU - 1];
  const idempotencyKey = `flash-${data.runTag}-vu-${__VU}`;

  const res = http.post(
    `${BASE_URL}/api/reservations`,
    JSON.stringify({
      eventId: data.eventId,
      ticketTypeId: data.ticketTypeId,
      quantity: 1,
    }),
    {
      headers: authHeaders(buyer.accessToken, buyer.ip, {
        'Idempotency-Key': idempotencyKey,
      }),
      tags: { step: 'flash_reserve' },
    }
  );

  if (res.status === 201) {
    reserveCreated.add(1);
  } else if (res.status === 409) {
    reserveSoldOut.add(1);
  } else if (res.status === 429) {
    reserveRateLimited.add(1);
  } else if (res.status >= 500 || res.status === 0) {
    reserveServerError.add(1);
  } else {
    reserveUnexpected.add(1);
    console.error(`Unexpected reserve status ${res.status}: ${res.body}`);
  }

  check(res, {
    'status is 201 or 409': (r) => r.status === 201 || r.status === 409,
  });
}

export function teardown(data) {
  const snapshot = getTicketTypeSnapshot(data.eventId, data.ticketTypeId);
  verifyInventoryInvariant('01-flash-sale-spike', snapshot, data.ticketStock);

  const expectedReserved = Math.min(BUYERS, data.ticketStock);
  const expectedAvailable = data.ticketStock - expectedReserved;

  if (snapshot.reservedQuantity !== expectedReserved || snapshot.quantityAvailable !== expectedAvailable) {
    fail(
      `Flash sale post-check failed: reserved=${snapshot.reservedQuantity} (expected ${expectedReserved}), available=${snapshot.quantityAvailable} (expected ${expectedAvailable})`
    );
  }
}
