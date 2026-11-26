# BateriaBarra

Mostra a bateria do **mouse Logitech** e dos **fones Bluetooth** em **todas as barras de tarefas** do Windows (multimonitor), ao lado do relógio. Não precisa do G HUB aberto nem de permissão de administrador.

![exemplo](docs/exemplo.png)

| Na barra | Significa |
|---|---|
| ⚡ e número azul | carregando |
| verde → amarelo → laranja → vermelho | nível da bateria (vermelho a partir de 15%) |
| cinza | mouse dormindo; mostra o último percentual lido |
| ícone sumiu | aparelho Bluetooth desconectado; volta sozinho ao reconectar |

## Instalar
1. Baixe o `BateriaBarra.exe` na página [Releases](../../releases) e coloque numa pasta fixa (ex.: `C:\Ferramentas\BateriaBarra`).
2. Abra. Como o executável **não é assinado**, o Windows pode mostrar "O Windows protegeu o computador". Clique em **Mais informações → Executar assim mesmo**. Se preferir, compile você mesmo (abaixo).
3. Botão direito no widget → **Iniciar com o Windows**.

## Uso
- **Clique**: atualiza na hora
- **Botão direito**: atualizar · iniciar com o Windows · editar configuração · Bluetooth · sair
- **Passar o mouse por cima**: nome do aparelho e status
- Some sozinho quando um jogo ou vídeo está em tela cheia naquele monitor

## Configuração (`config.ini`, criado ao lado do exe)
```ini
bluetooth=*          # parte do nome dos aparelhos Bluetooth, separados por ;  ex.: QCY;JBL   (* = todos)
logitech=1           # 1 = mostra mouse/teclado Logitech por receptor
alerta=15            # % a partir do qual fica vermelho
cores=gradiente      # ou "branco" (só fica vermelho no alerta)
```

## O que funciona
- **Logitech por receptor** LIGHTSPEED / Bolt / Unifying, com protocolo HID++ 2.0 (recursos 0x1004, 0x1000 ou 0x1001). Funciona com o G HUB aberto.
- **Fones e outros aparelhos Bluetooth** que informam a bateria ao Windows (o mesmo número que aparece em Configurações → Bluetooth). Muitos fones informam em degraus de 10%.
- Windows 10 e 11, qualquer quantidade de monitores e escalas de DPI diferentes.

Testado de fato com: **Logitech PRO 2 LIGHTSPEED** e **QCY H3 Pro**, Windows 11, 3 monitores (100% e 150%). Outros modelos devem funcionar pelo mesmo caminho, mas não foram testados.

**Não funciona**: teclado ou mouse de outras marcas ligado por cabo ou dongle, porque a bateria não chega ao Windows por esse caminho. **Não testado**: Logitech conectado direto por Bluetooth, sem receptor.

## Como funciona
- **Bluetooth**: lê a propriedade de bateria que o próprio Windows mantém (`DEVPKEY_Bluetooth_Battery`) e confere se o aparelho está conectado, porque o Windows guarda o último valor mesmo com ele desligado.
- **Logitech**: conversa com o receptor por HID++ 2.0, nas coleções HID curta (0x10) e longa (0x11).
- **Tela**: uma janelinha transparente por barra de tarefas, mantida logo acima dela. **Não injeta nada no Explorer**, então não derruba a barra.
- Cada mudança de leitura fica em `historico.csv` (abre no Excel).

## Compilar
Não precisa instalar nada: usa o compilador C# que já vem no Windows (.NET Framework 4.x).
```
build.cmd
```

## Diagnóstico
```
BateriaBarra.exe --diag    → grava diag.txt (Bluetooth, conversa HID++, posição das barras)
BateriaBarra.exe --demo    → valores falsos para conferir o visual
```
O `diag.txt` traz os endereços Bluetooth dos seus aparelhos. Revise antes de mandar para alguém.

## Desinstalar
Botão direito → desmarque **Iniciar com o Windows** → **Sair**. Depois, apague a pasta.
