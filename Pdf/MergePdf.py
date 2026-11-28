# python -m pip install img2pdf pypdf
from pathlib import Path
from pypdf import PdfWriter

out = Path("result.pdf")
pdfs = sorted(
    p for p in Path(".").iterdir()
    if p.suffix.lower() == ".pdf" and p.name != out.name
)

with PdfWriter() as writer:
    for p in pdfs:
        writer.append(p)
    writer.write(out)