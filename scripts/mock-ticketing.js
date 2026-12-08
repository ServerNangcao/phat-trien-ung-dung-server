const http = require('http');

// Minimal stand-in for the Ticketing module (TV4) contract, for live demo/verification only.
// GET /api/ticketing/reservations/{id}           -> active reservation (2 VIP tickets @ 125000 VND)
// GET /api/ticketing/events/{id}/tickets         -> tickets seeded via POST /__set-tickets
// POST /__set-tickets                            -> replace the ticket store (demo seeding)
// PUT  /api/ticketing/reservations/{id}/cancel   -> cancel reservation
// GET  /api/ticketing/events/{id}/ticket-types   -> ticket types for event
// PUT  /api/ticketing/reservations/{id}/payment-pending -> mark payment pending
// PUT  /api/ticketing/reservations/{id}/confirm  -> confirm reservation
// PUT  /api/ticketing/reservations/{id}/release  -> release reservation
// POST /api/ticketing/redeem                     -> redeem ticket by QR payload
// POST /api/ticketing/redeem-by-code             -> redeem ticket by code
// POST /api/ticketing/tickets/by-orders          -> get tickets by order IDs
// GET  /api/ticketing/tickets/mine?customerId=   -> get my tickets
// GET  /api/ticketing/events/{id}/tickets/count  -> get total issued tickets count
// GET  /api/ticketing/events/{id}/ticket-types/summary -> get ticket types summary
// POST /api/ticketing/tickets/issue              -> issue tickets for order
// DELETE /api/ticketing/orders/{id}/tickets      -> cancel tickets for order

const customerId = '99999999-9999-9999-9999-999999999999';
const eventId = '88888888-8888-8888-8888-888888888888';
const ticketTypeId = '77777777-7777-7777-7777-777777777777';
let tickets = [];

function send(res, status, payload) {
  res.statusCode = status;
  res.setHeader('Content-Type', 'application/json');
  res.end(JSON.stringify(payload));
}

http.createServer((req, res) => {
  if (req.method === 'POST' && req.url === '/__set-tickets') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      tickets = JSON.parse(body);
      send(res, 200, { seeded: tickets.length });
    });
    return;
  }

  // GET /api/ticketing/reservations/{id}
  if (req.method === 'GET' && req.url.startsWith('/api/ticketing/reservations/') && !req.url.includes('/cancel') && !req.url.includes('/confirm') && !req.url.includes('/release') && !req.url.includes('/payment-pending')) {
    const id = req.url.split('/').pop();
    send(res, 200, {
      Id: id,
      EventId: eventId,
      TicketTypeId: ticketTypeId,
      CustomerId: customerId,
      Quantity: 2,
      UnitPrice: 125000,
      ExpiresAtUtc: new Date(Date.now() + 10 * 60000).toISOString(),
      Status: 'Active',
      CustomerEmail: 'customer@example.com'
    });
    return;
  }

  // GET /api/ticketing/events/{id}/ticket-types
  if (req.method === 'GET' && req.url.startsWith('/api/ticketing/events/') && req.url.endsWith('/ticket-types')) {
    send(res, 200, [{
      Id: ticketTypeId,
      EventId: eventId,
      Name: 'VIP',
      Price: 125000,
      Capacity: 100,
      QuantityAvailable: 50,
      MaxPerOrder: 4,
      SoldQuantity: 50,
      ReservedQuantity: 10
    }]);
    return;
  }

  // PUT /api/ticketing/reservations/{id}/payment-pending
  if (req.method === 'PUT' && req.url.match(/^\/api\/ticketing\/reservations\/[^/]+\/payment-pending$/)) {
    send(res, 200, { success: true });
    return;
  }

  // PUT /api/ticketing/reservations/{id}/confirm
  if (req.method === 'PUT' && req.url.match(/^\/api\/ticketing\/reservations\/[^/]+\/confirm$/)) {
    send(res, 200, true);
    return;
  }

  // PUT /api/ticketing/reservations/{id}/release
  if (req.method === 'PUT' && req.url.match(/^\/api\/ticketing\/reservations\/[^/]+\/release$/)) {
    send(res, 200, { success: true });
    return;
  }

  // PUT /api/ticketing/reservations/{id}/cancel
  if (req.method === 'PUT' && req.url.match(/^\/api\/ticketing\/reservations\/[^/]+\/cancel$/)) {
    send(res, 200, { cancelled: true });
    return;
  }

  // POST /api/ticketing/redeem
  if (req.method === 'POST' && req.url === '/api/ticketing/redeem') {
    send(res, 200, {
      Status: 'Valid',
      TicketId: '11111111-1111-1111-1111-111111111111',
      TicketCode: 'TK-ABC123',
      TicketTypeName: 'VIP',
      UsedAt: null,
      Message: 'Vé hợp lệ'
    });
    return;
  }

  // POST /api/ticketing/redeem-by-code
  if (req.method === 'POST' && req.url === '/api/ticketing/redeem-by-code') {
    send(res, 200, {
      Status: 'Valid',
      TicketId: '11111111-1111-1111-1111-111111111111',
      TicketCode: 'TK-ABC123',
      TicketTypeName: 'VIP',
      UsedAt: null,
      Message: 'Vé hợp lệ'
    });
    return;
  }

  // POST /api/ticketing/tickets/by-orders
  if (req.method === 'POST' && req.url === '/api/ticketing/tickets/by-orders') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      // Return empty array for now - tests can seed via /__set-tickets
      send(res, 200, tickets);
    });
    return;
  }

  // GET /api/ticketing/tickets/mine
  if (req.method === 'GET' && req.url.startsWith('/api/ticketing/tickets/mine')) {
    send(res, 200, tickets);
    return;
  }

  // GET /api/ticketing/events/{id}/tickets/count
  if (req.method === 'GET' && req.url.startsWith('/api/ticketing/events/') && req.url.endsWith('/tickets/count')) {
    send(res, 200, tickets.length);
    return;
  }

  // GET /api/ticketing/events/{id}/ticket-types/summary
  if (req.method === 'GET' && req.url.startsWith('/api/ticketing/events/') && req.url.endsWith('/ticket-types/summary')) {
    send(res, 200, [{
      Id: ticketTypeId,
      EventId: eventId,
      Name: 'VIP',
      Price: 125000,
      TotalQuantity: 100,
      SoldQuantity: 50,
      AvailableQuantity: 40,
      ReservedQuantity: 10
    }]);
    return;
  }

  // POST /api/ticketing/tickets/issue
  if (req.method === 'POST' && req.url === '/api/ticketing/tickets/issue') {
    send(res, 200, [{
      Id: '22222222-2222-2222-2222-222222222222',
      EventId: eventId,
      OrderId: '33333333-3333-3333-3333-333333333333',
      TicketTypeId: ticketTypeId,
      CustomerId: customerId,
      CustomerEmail: 'customer@example.com',
      TicketCode: 'TK-XYZ789',
      EventTitle: 'Test Event',
      TicketTypeName: 'VIP',
      Status: 'Issued',
      QrPayload: 'QR_DATA_HERE',
      UsedAt: null,
      CreatedAt: new Date().toISOString()
    }]);
    return;
  }

  // DELETE /api/ticketing/orders/{id}/tickets
  if (req.method === 'DELETE' && req.url.match(/^\/api\/ticketing\/orders\/[^/]+\/tickets$/)) {
    send(res, 200, 1);
    return;
  }

  // GET /api/ticketing/events/{id}/tickets
  if (req.method === 'GET' && req.url.includes('/tickets')) {
    send(res, 200, tickets.map(t => ({
      Id: t.ticketId,
      EventId: t.eventId,
      OrderId: t.orderId,
      TicketTypeId: t.ticketTypeId,
      CustomerId: t.customerId,
      CustomerEmail: t.customerEmail || 'customer@example.com',
      TicketCode: t.ticketCode || `TK-${t.ticketId?.slice(0, 6).toUpperCase()}`,
      EventTitle: 'Test Event',
      TicketTypeName: t.ticketTypeName,
      Status: t.status,
      QrPayload: 'QR_DATA_HERE',
      UsedAt: t.usedAt || null,
      CreatedAt: t.issuedAtUtc || new Date().toISOString()
    })));
    return;
  }

  send(res, 404, {});
}).listen(5003, () => console.log('mock ticketing listening on 5003'));