// CLI: one bridge-output JSON on stdout (exit 0) or a fixed error code on stderr (exit 2).
// `widgets-bridge facts [--json] [...]` is the stable agent entry point: the same output as the bare call.
// `widgets-bridge diagnose [--json] [...]` prints the read diagnostics document (read-diagnostics 1.1.0) instead.
import { performance } from 'node:perf_hooks';
import { parseArgs, createSource, ownMetrics } from './options.mjs';
import { closeSddlHelper } from './sddl-helper.mjs';

const started = performance.now();
let output;
try {
  const options = parseArgs(process.argv.slice(2), { cli: true });
  const source = createSource(options);
  output = options.command === 'diagnose' ? source.diagnose() : source.read();
  process.stdout.write(`${JSON.stringify(output)}\n`);
  if (options.diagnostics) process.stderr.write(`${JSON.stringify({ bridge: { ...ownMetrics(), elapsed_ms: performance.now() - started, reader: source.reader?.stats ?? null } })}\n`);
} catch (error) {
  const code = error?.code === 'config_error'
    ? error.message
    : (typeof error?.diag?.detail === 'string' ? error.diag.detail : 'bridge_startup_failed');
  process.stderr.write(`${code}\n`);
  process.exitCode = 2;
} finally {
  closeSddlHelper();
}
