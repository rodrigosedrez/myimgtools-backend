import io
import threading
from fastapi import FastAPI, File, Form, UploadFile, HTTPException
from fastapi.responses import Response
from PIL import Image
from rembg import new_session, remove

app = FastAPI(title="MyImgTools AI Neural Engine (rembg ONNX)")

ALLOWED_MODELS = {
    "birefnet-general-lite",
    "isnet-general-use",
    "birefnet-general",
    "u2net",
}

_sessions = {}
_lock = threading.Lock()


def get_session(model_name: str):
    if model_name not in ALLOWED_MODELS:
        model_name = "birefnet-general-lite"
    with _lock:
        if model_name not in _sessions:
            _sessions[model_name] = new_session(model_name)
        return _sessions[model_name], model_name


@app.get("/health")
def health():
    return {
        "status": "Healthy",
        "engine": "rembg-onnx",
        "loadedModels": list(_sessions.keys()),
        "supportedModels": sorted(ALLOWED_MODELS),
    }


@app.post("/remove")
async def remove_background(
    file: UploadFile = File(...),
    model: str = Form("birefnet-general-lite"),
    alpha_matting: bool = Form(False),
):
    raw = await file.read()
    if not raw:
        raise HTTPException(status_code=400, detail="Arquivo vazio.")

    try:
        img = Image.open(io.BytesIO(raw)).convert("RGBA")
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Imagem inválida: {exc}")

    session, resolved_model = get_session(model.strip())
    out_img = remove(img, session=session, alpha_matting=alpha_matting)

    buf = io.BytesIO()
    out_img.save(buf, format="PNG")
    return Response(
        content=buf.getvalue(),
        media_type="image/png",
        headers={"X-Neural-Model": resolved_model},
    )
