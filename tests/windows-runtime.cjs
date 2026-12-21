'use strict';
// Run with the package's Node. Hold both processes open for the parent
// PowerShell probe to inspect the loaded modules, including the VC runtime.
const {spawn} = require('node:child_process');
const {createInterface} = require('node:readline');
const path = require('node:path');
const local = file => path.join(process.cwd(), file);
const {Endpoint} = require(local('peer/node_modules/@number0/iroh'));
if (!Endpoint) throw new Error('Iroh did not load');
const helper = spawn(local('bin/subbs-core.exe'), [], {stdio:['pipe','pipe','inherit']});
const lines = createInterface({input:helper.stdout});
const timeout = setTimeout(() => { helper.kill(); process.exit(1); }, 30000);
helper.on('exit', code => {
  clearTimeout(timeout);
  process.exit(code === 0 ? 0 : 1);
});
lines.once('line', line => {
  const reply = JSON.parse(line);
  if (reply.event !== 'completed' || reply.data?.name !== 'subbs-core') throw new Error(line);
  console.log(helper.pid);
  process.stdin.on('end', () => helper.stdin.end());
  process.stdin.resume();
});
helper.stdin.write(JSON.stringify({version:1, command:'hello', jobId:'runtime'}) + '\n', 'utf8');
