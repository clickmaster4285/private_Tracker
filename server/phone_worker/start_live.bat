@echo off
setlocal
cd /d "%~dp0"
python run_live.py --config config.yaml --backend onnx %*
endlocal
