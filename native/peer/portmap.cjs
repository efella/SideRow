'use strict';
const dgram = require('node:dgram');
const http = require('node:http');
const os = require('node:os');

function getPrivateIPv4Candidates() {
  const result = [];
  const ifaces = os.networkInterfaces();
  for (const list of Object.values(ifaces)) {
    if (!Array.isArray(list)) continue;
    for (const info of list) {
      if (info.family !== 'IPv4' || info.internal) continue;
      const parts = info.address.split('.').map(Number);
      if (parts.length !== 4 || parts.some(n => Number.isNaN(n))) continue;
      const isPrivate =
        parts[0] === 10 ||
        (parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31) ||
        (parts[0] === 192 && parts[1] === 168);
      if (isPrivate) {
        result.push({
          localIp: info.address,
          gateway: `${parts[0]}.${parts[1]}.${parts[2]}.1`,
        });
      }
    }
  }
  return result;
}

function tryNatPmp(localIp, gateway, internalPort, leaseSeconds, signal) {
  return new Promise(resolve => {
    let socket;
    let settled = false;
    let externalIp = null;
    const finish = value => {
      if (settled) return;
      settled = true;
      try { socket?.close(); } catch {}
      resolve(value);
    };
    if (signal.aborted) return finish(null);
    signal.addEventListener('abort', () => finish(null), { once: true });

    try {
      socket = dgram.createSocket('udp4');
      socket.on('error', () => finish(null));
      socket.on('message', msg => {
        if (msg.length >= 12 && msg[0] === 0 && msg[1] === 128) {
          const resultCode = msg.readUInt16BE(2);
          if (resultCode === 0) {
            externalIp = `${msg[8]}.${msg[9]}.${msg[10]}.${msg[11]}`;
            const req = Buffer.alloc(12);
            req[0] = 0; // version
            req[1] = 1; // opcode: map UDP
            req.writeUInt16BE(0, 2); // reserved
            req.writeUInt16BE(internalPort, 4);
            req.writeUInt16BE(internalPort, 6);
            req.writeUInt32BE(leaseSeconds, 8);
            socket.send(req, 5351, gateway);
          } else {
            finish(null);
          }
        } else if (msg.length >= 16 && msg[0] === 0 && msg[1] === 129) {
          const resultCode = msg.readUInt16BE(2);
          const mappedPort = msg.readUInt16BE(10);
          if (resultCode === 0 && mappedPort > 0 && externalIp) {
            finish({
              externalIp,
              externalPort: mappedPort,
              protocol: 'NAT-PMP',
              cleanup: () => new Promise(done => {
                try {
                  const s = dgram.createSocket('udp4');
                  const req = Buffer.alloc(12);
                  req[0] = 0; req[1] = 1;
                  req.writeUInt16BE(internalPort, 4);
                  req.writeUInt16BE(0, 6);
                  req.writeUInt32BE(0, 8);
                  s.send(req, 5351, gateway, () => { try { s.close(); } catch {} done(); });
                  setTimeout(() => { try { s.close(); } catch {} done(); }, 250).unref();
                } catch { done(); }
              }),
            });
          } else {
            finish(null);
          }
        }
      });
      socket.bind(0, localIp, () => {
        if (settled) return;
        const extReq = Buffer.from([0, 0]);
        socket.send(extReq, 5351, gateway);
      });
    } catch { finish(null); }
  });
}

function httpRequest(urlStr, options = {}, body = null, signal = null) {
  return new Promise((resolve, reject) => {
    let url;
    try { url = new URL(urlStr); } catch (e) { return reject(e); }
    if (url.protocol !== 'http:') return reject(Error('Unsupported UPnP URL'));
    const req = http.request({
      hostname: url.hostname,
      port: url.port || 80,
      path: url.pathname + url.search,
      method: options.method || 'GET',
      headers: options.headers || {},
      signal,
    }, res => {
      const chunks = [];
      let total = 0;
      res.on('data', chunk => {
        total += chunk.length;
        if (total > 262144) { req.destroy(); reject(Error('Response too large')); return; }
        chunks.push(chunk);
      });
      res.on('end', () => resolve({ status: res.statusCode || 0, text: Buffer.concat(chunks).toString('utf8') }));
    });
    req.on('error', reject);
    if (body) req.write(body);
    req.end();
  });
}

function findWanService(xml, baseUrl) {
  const serviceBlocks = xml.match(/<service>[\s\S]*?<\/service>/gi) || [];
  for (const block of serviceBlocks) {
    const typeMatch = block.match(/<serviceType>([^<]*(?:WANIPConnection|WANPPPConnection):[12])<\/serviceType>/i);
    const ctrlMatch = block.match(/<controlURL>([^<]+)<\/controlURL>/i);
    if (typeMatch && ctrlMatch) {
      return {
        serviceType: typeMatch[1].trim(),
        controlUrl: new URL(ctrlMatch[1].trim(), baseUrl).href,
      };
    }
  }
  return null;
}

async function soapCall(service, action, innerXml, signal) {
  const body = `<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:${action} xmlns:u="${service.serviceType}">${innerXml}</u:${action}></s:Body></s:Envelope>`;
  return httpRequest(service.controlUrl, {
    method: 'POST',
    headers: {
      'Content-Type': 'text/xml; charset="utf-8"',
      'SOAPAction': `"${service.serviceType}#${action}"`,
      'Content-Length': Buffer.byteLength(body),
    },
  }, body, signal);
}

function tryUpnp(localIp, internalPort, leaseSeconds, signal) {
  return new Promise(resolve => {
    let socket;
    let settled = false;
    const seen = new Set();
    const finish = value => {
      if (settled) return;
      settled = true;
      try { socket?.close(); } catch {}
      resolve(value);
    };
    if (signal.aborted) return finish(null);
    signal.addEventListener('abort', () => finish(null), { once: true });

    try {
      socket = dgram.createSocket({ type: 'udp4', reuseAddr: true });
      socket.on('error', () => finish(null));
      socket.on('message', async msg => {
        if (settled) return;
        const text = msg.toString('utf8');
        const loc = text.match(/^LOCATION:\s*(.+)$/im)?.[1]?.trim();
        if (!loc || seen.has(loc)) return;
        seen.add(loc);
        try {
          const desc = await httpRequest(loc, {}, null, signal);
          if (desc.status < 200 || desc.status >= 300) return;
          const service = findWanService(desc.text, loc);
          if (!service) return;
          const extRes = await soapCall(service, 'GetExternalIPAddress', '', signal);
          const externalIp = extRes.text.match(/<NewExternalIPAddress>([^<]+)<\/NewExternalIPAddress>/i)?.[1]?.trim();
          if (!externalIp || !/^\d{1,3}(?:\.\d{1,3}){3}$/.test(externalIp)) return;
          const mapXml =
            `<NewRemoteHost></NewRemoteHost>` +
            `<NewExternalPort>${internalPort}</NewExternalPort>` +
            `<NewProtocol>UDP</NewProtocol>` +
            `<NewInternalPort>${internalPort}</NewInternalPort>` +
            `<NewInternalClient>${localIp}</NewInternalClient>` +
            `<NewEnabled>1</NewEnabled>` +
            `<NewPortMappingDescription>WatchTogether</NewPortMappingDescription>` +
            `<NewLeaseDuration>${leaseSeconds}</NewLeaseDuration>`;
          const mapRes = await soapCall(service, 'AddPortMapping', mapXml, signal);
          if (mapRes.status >= 200 && mapRes.status < 300) {
            finish({
              externalIp,
              externalPort: internalPort,
              protocol: 'UPnP',
              cleanup: async () => {
                try {
                  const delCtrl = new AbortController();
                  const delTimer = setTimeout(() => delCtrl.abort(), 300);
                  delTimer.unref();
                  await soapCall(
                    service,
                    'DeletePortMapping',
                    `<NewRemoteHost></NewRemoteHost><NewExternalPort>${internalPort}</NewExternalPort><NewProtocol>UDP</NewProtocol>`,
                    delCtrl.signal);
                  clearTimeout(delTimer);
                } catch {}
              },
            });
          }
        } catch {}
      });
      socket.bind(0, localIp, () => {
        if (settled) return;
        for (const st of [
          'urn:schemas-upnp-org:device:InternetGatewayDevice:1',
          'urn:schemas-upnp-org:service:WANIPConnection:1',
        ]) {
          const query = Buffer.from(
            'M-SEARCH * HTTP/1.1\r\n' +
            'HOST: 239.255.255.250:1900\r\n' +
            'MAN: "ssdp:discover"\r\n' +
            'MX: 1\r\n' +
            `ST: ${st}\r\n\r\n`
          );
          socket.send(query, 1900, '239.255.255.250');
        }
      });
    } catch { finish(null); }
  });
}

async function mapUdpPort(internalPort, { timeoutMs = 1200, leaseSeconds = 3600 } = {}) {
  if (!Number.isInteger(internalPort) || internalPort < 1 || internalPort > 65535) return null;
  const candidates = getPrivateIPv4Candidates();
  if (!candidates.length) return null;

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  timer.unref();
  try {
    const tasks = [];
    for (const { localIp, gateway } of candidates.slice(0, 3)) {
      tasks.push(tryNatPmp(localIp, gateway, internalPort, leaseSeconds, controller.signal));
      tasks.push(tryUpnp(localIp, internalPort, leaseSeconds, controller.signal));
    }
    const winner = await new Promise(resolve => {
      let remaining = tasks.length;
      for (const task of tasks) {
        task.then(result => {
          if (result) {
            controller.abort();
            resolve(result);
          } else if (--remaining === 0) {
            resolve(null);
          }
        }).catch(() => {
          if (--remaining === 0) resolve(null);
        });
      }
    });
    return winner;
  } finally {
    clearTimeout(timer);
    controller.abort();
  }
}

module.exports = { mapUdpPort, getPrivateIPv4Candidates };
