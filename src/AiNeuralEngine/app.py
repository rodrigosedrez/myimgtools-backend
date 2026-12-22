import gc
import io
import threading
from fastapi import FastAPI, File, Form, UploadFile, HTTPException
from fastapi.responses import Response
from PIL import Image
from rembg import new_session, remove

app = FastAPI(title="MyImgTools AI Neural Engine (rembg ONNX)")

ALLOWED_MODELS = {
    "isnet-general-use",
    "u2net",
    "u2net_human_seg",
    "u2netp",
    "silueta",
}

MAX_INFERENCE_DIM = 1400

_active_model_name = None
_active_session = None
_lock = threading.Lock()


def get_session(model_name: str):
    global _active_model_name, _active_session
    # BiRefNet exige >2.8GB de RAM em CPU e causa OOM em containers 2.5GB; redireciona com segurança para IS-Net
    if model_name not in ALLOWED_MODELS:
        model_name = "isnet-general-use"
    with _lock:
        if _active_model_name == model_name and _active_session is not None:
            return _active_session, model_name
        # Evict previous model to keep RAM strictly bounded inside container limits
        _active_session = None
        _active_model_name = None
        gc.collect()
        _active_session = new_session(model_name)
        _active_model_name = model_name
        return _active_session, model_name


@app.get("/health")
def health():
    return {
        "status": "Healthy",
        "engine": "rembg-onnx",
        "loadedModels": [_active_model_name] if _active_model_name else [],
        "supportedModels": sorted(ALLOWED_MODELS),
    }


@app.post("/remove")
async def remove_background(
    file: UploadFile = File(...),
    model: str = Form("isnet-general-use"),
    alpha_matting: bool = Form(False),
):
    raw = await file.read()
    if not raw:
        raise HTTPException(status_code=400, detail="Arquivo vazio.")

    try:
        orig_img = Image.open(io.BytesIO(raw)).convert("RGBA")
    except Exception as exc:
        raise HTTPException(status_code=400, detail=f"Imagem inválida: {exc}")

    session, resolved_model = get_session(model.strip())

    # Downscale oversized images for mask inference only, then apply mask at full original resolution
    orig_w, orig_h = orig_img.size
    longest = max(orig_w, orig_h)
    if longest > MAX_INFERENCE_DIM:
        scale = MAX_INFERENCE_DIM / float(longest)
        inf_w = max(1, int(round(orig_w * scale)))
        inf_h = max(1, int(round(orig_h * scale)))
        inf_img = orig_img.resize((inf_w, inf_h), Image.LANCZOS)
        mask_img = remove(inf_img, session=session, only_mask=True, alpha_matting=alpha_matting)
        if mask_img.mode != "L":
            mask_img = mask_img.convert("L")
        full_mask = mask_img.resize((orig_w, orig_h), Image.LANCZOS)
        out_img = orig_img.copy()
        out_img.putalpha(full_mask)
        del inf_img, mask_img, full_mask
    else:
        out_img = remove(orig_img, session=session, alpha_matting=alpha_matting)

    buf = io.BytesIO()
    out_img.save(buf, format="PNG")
    del out_img, orig_img
    gc.collect()

    return Response(
        content=buf.getvalue(),
        media_type="image/png",
        headers={"X-Neural-Model": resolved_model},
    )
