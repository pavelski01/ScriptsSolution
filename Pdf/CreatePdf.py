# python -m pip install img2pdf pypdf
import img2pdf
import os

for jpg_file in os.listdir("."):
    if not jpg_file.lower().endswith((".jpg", ".jpeg")):
        continue
    pdf_file = os.path.splitext(jpg_file)[0] + ".pdf"
    with open(pdf_file, "wb") as f:
        f.write(img2pdf.convert(jpg_file))