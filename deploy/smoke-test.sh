#!/bin/sh
# Checks the kenny image: Blazor's script and the OCR tools, with a synthetic page. Prints no document content.
# Usage: docker run --rm --entrypoint /app/smoke-test.sh kenny:local
set -eu
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT

ls /app/wwwroot/_framework/blazor.web*.js >/dev/null 2>&1 || { echo "FAIL: blazor.web.js missing from the publish"; exit 1; }
echo "ocrmypdf $(ocrmypdf --version)"
echo "tesseract $(tesseract --version 2>&1 | head -n1)"
echo "ghostscript $(gs --version)"
for lang in deu eng; do
    tesseract --list-langs 2>/dev/null | grep -qx "$lang" || { echo "FAIL: tesseract language $lang missing"; exit 1; }
done

# A synthetic A4 page, rasterised and recognised again.
gs -q -sDEVICE=pdfwrite -sPAPERSIZE=a4 -o "$dir/in.pdf" \
   -c "/Helvetica findfont 36 scalefont setfont 72 700 moveto (Synthetisches Testdokument) show showpage"
ocrmypdf -q -l deu+eng --force-ocr --output-type pdfa --sidecar "$dir/text.txt" "$dir/in.pdf" "$dir/out.pdf"
grep -q "Testdokument" "$dir/text.txt" || { echo "FAIL: OCR did not find the test text"; exit 1; }

echo "OK: Blazor script and OCR tools present"
