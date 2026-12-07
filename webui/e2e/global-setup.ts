import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

// Every run tests the current sources: the web UI and the test daemon are rebuilt first
// (about four seconds when nothing changed).
export default function globalSetup(): void {
  const webui = fileURLToPath(new URL('..', import.meta.url));
  execFileSync('npm', ['run', '--silent', 'build'], { cwd: webui, stdio: 'inherit' });
  execFileSync('dotnet', ['build', 'e2e/daemon/Sockseek.WebUi.TestHost.csproj', '--configuration', 'Release',
    '-p:OpenApiGenerateDocuments=false', '--nologo', '-v', 'q'], { cwd: webui, stdio: 'inherit' });
}
