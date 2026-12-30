#!/usr/bin/env bash
# Run only against this trusted sample. Temporary build outputs stay isolated.
set -euo pipefail
cd "$(dirname "$0")/.."
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
provider=build/providers/xray-provider-csharp
"$provider" instrument examples/Checkout "$tmp/plan" Checkout
dotnet build examples/Checkout/Host -c Release --artifacts-path "$tmp/artifacts" \
  "-p:CustomAfterMicrosoftCommonTargets=$tmp/plan/Xray.targets"
for scenario in approved declined empty; do
  XRAY_TRACE_CASE="$scenario" XRAY_TRACE_DIR="$tmp/traces" \
    dotnet "$tmp/artifacts/bin/Host/release/Host.dll" "$scenario"
done
mkdir -p reports
"$provider" observe "$tmp/plan" "$tmp/traces" reports/checkout.json

# Illustrate a PR that changes only the container lifetime and a callback.
# Scan the synthetic base without compiling or executing it.
cp -R examples/Checkout "$tmp/base"
sed -i -e 's/AddKeyedTransient<IPayment, CardPayment>/AddKeyedScoped<IPayment, CardPayment>/' \
  -e 's/Console.WriteLine("Receipt created");/if (!order.Member) Console.WriteLine("Receipt created");/' \
  "$tmp/base/Infrastructure/Adapters.cs"
"$provider" "$tmp/base" reports/checkout-base.json Checkout
