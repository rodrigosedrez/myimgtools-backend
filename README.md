# MyImgTools — Backend de Produção (Docker + Nginx)

Repositório privado do backend da plataforma **MyImgTools**, configurado para rodar **em paralelo com outras APIs** no mesmo servidor Docker sem conflitos.

## Isolamento Garantido no Servidor
- **Projeto Docker dedicado:** `name: myimgtools-prod` (todos os containers `myimgtools-prod-*`, rede `myimgtools_net` e volumes `myimgtools_prod_*` são isolados).
- **Porta isolada:** o Nginx sobe na porta **`8090`** por padrão (`NGINX_HTTP_PORT=8090` no `.env`), evitando colisão com a porta `80`/`443` da outra API que já roda no servidor.
- **Zero comandos destrutivos globais:** o deploy nunca executa `docker prune` global nem toca em containers fora do projeto `myimgtools-prod`.

## Onde Colocar as Senhas (GitHub Secrets — Repositório Privado)
No GitHub do repositório **backend**, acesse:
**Settings → Secrets and variables → Actions → New repository secret** e cadastre:

| Secret | Valor |
| --- | --- |
| `SERVER_HOST` | IP do servidor (ex.: `5.78.203.242`) |
| `SERVER_USER` | `root` |
| `SERVER_SSH_PASSWORD` | Senha SSH do `root` (ou use `SERVER_SSH_KEY` se preferir chave privada SSH) |
| `SERVER_PORT` | `22` (opcional) |
| `SERVER_APP_DIR` | `/opt/myimgtools-backend` (opcional) |
| `GH_REPO_TOKEN` | Personal Access Token (Fine-grained, permissão **Contents: Read-only** neste repo privado) para o servidor fazer `git clone`/`git fetch` sem pedir senha |

## Arquivo `.env` Local no Servidor (Nunca vai para o Git)
Antes do primeiro deploy, conecte no servidor via SSH e crie apenas o `.env` da pasta `/opt/myimgtools-backend`:
```bash
mkdir -p /opt/myimgtools-backend
cd /opt/myimgtools-backend
# Cole o conteúdo do .env.example preenchido com seus segredos reais:
nano .env
```
Depois disso, qualquer `git push` na branch `main` fará build, testes e deploy automático do `myimgtools-prod` sem tocar na outra API.
