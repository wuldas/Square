import { dotnet } from "./_framework/dotnet.js";
import { runSquare } from "./square.js";

const page = new URLSearchParams(location.search).get("page") ?? location.pathname;
await runSquare(dotnet.withApplicationArguments(page));
