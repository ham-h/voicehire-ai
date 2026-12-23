# VoiceHire AI

An AI technical interviewer for interview practice and first-round screening. A candidate answers by voice or by typing. The interviewer asks questions from a question bank, asks follow-ups and adapts the difficulty. A separate evaluator then scores each answer against a rubric and backs its marks with the candidate's own words.

.NET 10 · Blazor Web App (Interactive Server) · ASP.NET Core Identity · EF Core 10 + SQL Server · OpenAI Realtime (WebRTC) · Google Gemini

## Screenshots

These show the real pages with made-up sample data; the interviewer's messages and the marks were written by hand, not produced by a live AI.

**Text-chat interview, with the animated interviewer**

![Text-chat interview, with a drawn interviewer above the conversation](docs/images/chat.png)

**Report**

![Interview report with a total score, marks per criterion and quoted evidence](docs/images/report.png)

**Reviews**

![Reviews page listing interviews with their status and scores](docs/images/reviews.png)

**Some of the interviewer looks an admin can choose**

![Six drawn interviewers with different hair, skin, clothes and glasses](docs/images/interviewers.png)

## Highlights

- **The server runs the interview, not the AI.** The model has to ask for each question through a tool call, and C# code chooses the question and enforces the question and time limits.
- **The model never produces the total score.** It gives 1–5 marks per criterion, and C# calculates the 0–100 score.
- **Evidence is checked.** A quote that doesn't appear in the transcript is dropped, and the answer is flagged for human review.
- **API keys never reach the browser**, even for live voice.
- **Switchable AI provider** (OpenAI or Gemini) for text chat, scoring and question import, with fallback models when Gemini is busy.
- **Free voice mode** using the browser's own speech recognition and voice, with no paid key.
- **Drawn, animated interviewer** in every mode. Admins can change its look, or show a still photo instead. The photo is never animated, and the label always says "AI interviewer".
- **Human review:** reviewers enter their own score and notes. The AI's score is kept, and the page shows how far the two are apart.
- **Question import** from PDF, Word or text files, with nothing saved until a reviewer approves it.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for how it works.

## Status

| Feature | State |
|---|---|
| Text-chat interview, scoring and report on Gemini | Working, run end to end with the live API |
| Adaptive difficulty, question limit and time limit | Working, unit tested |
| Question import | Working; run on live Gemini with a sample Word file |
| Free voice interview | Built; checked in the browser with simulated speech, **not yet with a real microphone** |
| Animated interviewer | Working. A drawing, not photoreal; its mouth movement is approximate except with OpenAI voice |
| Voice interview (OpenAI Realtime) | Built, but **not yet run against the live API** |
| Interviewer page (drawn look or photo) | Working, unit tested and checked in the browser |
| Reviews page, Retry scoring, closing of unfinished interviews | Working, unit tested and checked in the browser |
| Password-reset and confirmation emails | Built and tested against a fake mail server; needs SMTP settings |

This is a learning and portfolio project, not a production service. Scores are a coaching signal, not a hiring decision, and their accuracy hasn't been measured against human marking.

## Run it

You need the .NET 10 SDK (10.0.405 or later includes the latest security fixes at the time of writing) and SQL Server LocalDB. To use another SQL Server, change `ConnectionStrings:DefaultConnection`.

Set a key for the provider you want. Development uses Gemini for text chat, scoring and import; voice needs OpenAI.

```bash
dotnet user-secrets --project src/VoiceHire.Web set "Gemini:ApiKey" "<key from Google AI Studio>"
dotnet user-secrets --project src/VoiceHire.Web set "OpenAI:ApiKey" "<key from platform.openai.com>"
```

To manage question banks, make your own account an admin:

```bash
dotnet user-secrets --project src/VoiceHire.Web set "Pilot:AdminEmails:0" "you@example.com"
```

Then start the app and register an account:

```bash
dotnet run --project src/VoiceHire.Web --launch-profile https
```

In Development, the database is created and seeded on startup with a Junior .NET Developer template (16 questions and a 4-criterion rubric), and email confirmation is skipped.

Run the tests with `dotnet test`. They use in-memory SQLite and a fake AI, so they need no keys.

## Configuration

| Setting | Purpose |
|---|---|
| `AI:Provider` | `OpenAI` or `Gemini`, for text chat, scoring and question import |
| `Gemini:TextInterviewModel`, `AssessmentModel`, `QuestionExtractionModel` | Gemini models for each job |
| `Gemini:FallbackModels` | Models to try when the chosen one is busy or slow |
| `Gemini:ChatTimeoutSeconds` | Time limit for each chat attempt (20 by default) |
| `OpenAI:RealtimeModel`, `TranscriptionModel`, `AssessmentModel` | OpenAI models for each job |
| `Pilot:AutoEnrollUsers` | Adds every signed-in user to the sample organization |
| `Pilot:AdminEmails` | Accounts that are admins of the sample organization |
| `Email:Host`, `Port`, `Username`, `Password`, `FromAddress`, `Security` | SMTP server for account emails. Port 587 with STARTTLS by default. Nothing is sent until `Host` and `FromAddress` are set. Keep the password in user-secrets |

Restart the app after changing a setting. Check model names against the provider's current list.

## API

All routes require a signed-in user.

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/interview-templates` | Templates in the caller's organizations |
| POST | `/api/interviews` | Create an interview: `{ "templateId": "..." }` |
| GET | `/api/interviews/{id}` | Interview state |
| GET | `/api/interviews/{id}/turns` | Saved transcript |
| POST | `/api/interviews/{id}/realtime-session` | Voice: SDP offer in, SDP answer out |
| POST | `/api/interviews/{id}/chat` | Start a text chat |
| GET | `/api/interviews/{id}/chat` | Current text chat |
| POST | `/api/interviews/{id}/chat/messages` | Send a message: `{ "text": "..." }` |
| POST | `/api/interviews/{id}/finish` | End the interview and queue scoring |
| GET | `/api/interviews/{id}/report` | Report, or 202 while scoring |
| POST | `/api/interviews/{id}/report/review` | Reviewer score adjustment and notes |

## Known limitations

- Failed scoring is retried with a button or when the app restarts, not on a timer.
- Free voice works in Edge and Chrome only, and the browser sends the audio to its maker (Microsoft or Google) to recognise it.
- If the server's connection to a voice call drops, it doesn't reconnect by itself.
- The report queue and live calls are held in memory, so the app runs on one server only.
- Behind a proxy, set up forwarded headers, or every visitor shares one per-IP login limit.
- Before hosting it, set `AllowedHosts`, because links in emails use the address of the request.

## How it was built

Built with help from an AI coding assistant (Claude Code).
