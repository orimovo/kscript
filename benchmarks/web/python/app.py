# The same three pages as benchmarks/web/kscript, on FastAPI, served by uvicorn (uvloop + httptools).
# Handlers are async, the fast path in FastAPI. The page goes through Jinja2, FastAPI's usual templates; WORKERS sets how many uvicorn processes run.
import os

from fastapi import FastAPI
from fastapi.responses import HTMLResponse
from pydantic import BaseModel
from fastapi.templating import Jinja2Templates
from fastapi import Request

app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)
templates = Jinja2Templates(directory=os.path.join(os.path.dirname(__file__), 'templates'))
templates.env.trim_blocks = True


@app.get('/hello', response_class=HTMLResponse)
async def hello():
    return HTMLResponse('Hello, world!')


class User(BaseModel):
    id: int
    name: str
    email: str
    roles: list[str]
    active: bool


@app.get('/api/users/{id}')
async def user(id: int) -> User:
    return User(id=id, name=f'User {id}', email=f'user{id}@example.com', roles=['admin', 'editor', 'viewer'], active=True)


@app.get('/page', response_class=HTMLResponse)
async def page(request: Request):
    items = [{'id': n, 'name': f'Item {n}'} for n in range(1, 101)]
    return templates.TemplateResponse(request, 'page.html', {'items': items})


if __name__ == '__main__':
    import uvicorn
    uvicorn.run('app:app', host='127.0.0.1', port=int(os.environ.get('PORT', 8105)), workers=int(os.environ.get('WORKERS', 1)),
                loop='uvloop', http='httptools', access_log=False, log_level='warning')
