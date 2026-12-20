<# Runs the relay on this PC for testing: it listens on TCP+UDP 2846 (health on http://localhost:8080/healthz). #>
Push-Location (Join-Path $PSScriptRoot '..\server')
try { go run . } finally { Pop-Location }
