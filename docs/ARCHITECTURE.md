# Architecture

How VoiceHire AI works. For setup and configuration, see the [README](../README.md).

## Overview

It is one ASP.NET Core application, split into layers (Clean Architecture). Each layer only depends on the ones below it.

```
Browser  (Blazor UI over SignalR; voice.js and speech.js for voice, avatar.js for the interviewer)
   │
VoiceHire.Web             pages, REST API, login, rate limits
   │
VoiceHire.Infrastructure  database, OpenAI and Gemini clients, background workers, email, PDF/Word reading
   │
VoiceHire.Application     the use cases: run an interview, build a report, review it, import questions
   │
VoiceHire.Domain          entities and pure rules: scoring formula, difficulty
```

| Project | Most important classes |
|---|---|
| `VoiceHire.Domain` | `InterviewSession`, `InterviewTurn`, `ScoreCalculator`, `DifficultyPolicy` |
| `VoiceHire.Application` | `InterviewOrchestrator`, `TextInterviewService`, `ReportGenerator`, `AssessmentValidator`, `QuestionImportService`, `ReviewService`, `InterviewerProfileService`, `PhotoCleaner`, `InterviewAccess` |
| `VoiceHire.Infrastructure` | `VoiceHireDbContext`, `OpenAiRealtimeProvider`, `RealtimeCallMonitor`, `GeminiApi`, `AnswerAssessmentService`, `ReportWorker`, `StaleInterviewCloser`, `SmtpMailer` |
| `VoiceHire.Web` | `Home`, `InterviewRoom`, `Report`, `ManageQuestions`, `Reviews`, `ManageInterviewer`, `InterviewerAvatar`, `DrawnInterviewer`, `RequestLimits`, `InterviewEndpoints`, `voice.js`, `speech.js`, `avatar.js` |
| `VoiceHire.Tests` | Rules, interview flow, scoring, import, review, email and provider tests |

The Application layer defines interfaces such as `ITextInterviewModel` and `IAnswerAssessmentService`. Infrastructure implements them. That is why the AI provider can change without touching the interview rules, and why tests can use a fake AI.

**`InterviewOrchestrator` is the center of the app.** It creates sessions, picks each question, adjusts difficulty, enforces limits, saves what was said and finishes the interview. Voice and text interviews both use it, so they follow the same rules.

## What happens in an interview

### All modes

1. The candidate picks a template (for example "Junior .NET Developer") on the Home page. `CreateSessionAsync` checks that they belong to the organization and creates an `InterviewSession`.
2. They tick the consent box, then choose voice, free voice or text chat. Free voice counts as text, so those two can be swapped when resuming. OpenAI voice and text can't.
3. The AI greets them and calls a tool named `get_next_question`. **The server**, not the AI, chooses the question.
4. The candidate answers. The AI may ask up to two short follow-ups.
5. The AI calls `get_next_question` again and reports how the last answer went: `strong`, `partial`, `weak` or `no_answer`. This only changes the difficulty; it is never used as a score.
6. The interview ends when the question limit or time limit is reached, the questions run out, or the candidate stops. A report is then queued.

### How the next question is chosen

- A strong answer moves the difficulty up one level, and a weak or missing answer moves it down one. A partial answer keeps it the same. The levels are Basic, Intermediate and Advanced.
- From the active questions in this template that haven't been asked, the server prefers the closest difficulty, then a topic not covered yet, then picks at random.

### Text chat

```
Candidate types → InterviewRoom (Blazor) → TextInterviewService
    1. save the candidate's message
    2. time limit passed? → close politely and finish, without calling the AI
    3. send instructions + conversation to the AI
    4. AI calls get_next_question or end_interview → InterviewOrchestrator answers
    5. save the AI's reply and show it
```

The conversation is rebuilt from the database for each reply, so a page refresh or server restart doesn't lose it.

### Free voice

```
Candidate speaks → browser turns speech into text → TextInterviewService → browser reads the reply aloud
```

`speech.js` puts the browser's own speech recognition and speech synthesis around the text chat, so the server treats it as a text interview with the same rules. An answer is sent after 4 seconds of silence or with a button. It stops listening while the interviewer speaks, because otherwise the microphone would hear the interviewer and treat it as an answer.

### The animated interviewer

`DrawnInterviewer` is an SVG drawing that `avatar.js` moves. With OpenAI voice, the mouth follows the loudness of the real audio. The browser's own speech gives no access to its audio, so there the mouth moves on each word. In text chat it moves for a few seconds when a reply arrives. If the computer is set to reduce motion, only the mouth moves.

Each organization can change the drawing or show a photo (`InterviewerProfile`; no row means the default drawing). `InterviewerAvatar` decides which to show. The photo stays still and only a ring around it moves, because a talking photo would show a real person saying things they never said.

### Voice (OpenAI Realtime)

```
Browser ── SDP offer ──▶ our server ── offer + secret key ──▶ OpenAI
Browser ◀─ SDP answer ── our server ◀─ answer + call_id ───── OpenAI
Browser ◀═══════════ live audio over WebRTC ════════════════▶ OpenAI
                         our server ◀── WebSocket (call_id) ─▶ OpenAI
                         (RealtimeCallMonitor)
```

1. `voice.js` opens the microphone and creates a WebRTC **SDP offer**, which describes the audio connection.
2. The browser sends the offer to our API. The server adds the secret key and forwards it to OpenAI, so **the browser never sees the key**.
3. Audio then flows directly between the browser and OpenAI, which keeps the delay low.
4. The server opens its own second connection to the same call, often called a **sideband** connection. `RealtimeCallMonitor` uses it to save the transcript, answer the AI's tool calls and enforce the time limit.
5. Captions in the browser are only for display. Even if a candidate changed the page, the saved transcript wouldn't change.

**The late transcript problem:** the text of an answer can arrive after the AI has moved to the next question. When the candidate's speech is committed, the monitor notes which question was open (`item_id → question number`). When the text arrives later, it is saved under the right question.

### Interview states

`Created → InProgress → Completed → Evaluating → Evaluated`

There are two other endings: `Abandoned` (it ended with no answers, so there is nothing to mark) and `EvaluationFailed` (scoring had an error). A failed interview is scored again when someone presses Retry scoring, or the next time the app starts. `StaleInterviewCloser` ends interviews still open 10 minutes after their time limit.

## Scoring

Scoring happens after the interview, in a background worker (`ReportWorker`), using a separate AI request from the interviewer.

1. `AnswerAssessmentService` sends one question at a time: the question, the expected concepts, the rubric and that part of the transcript. The AI must reply in a fixed JSON format.
2. The AI gives each criterion a mark from 1 to 5, with quotes as evidence, missing concepts and feedback.
3. `AssessmentValidator` rejects missing or out-of-range marks. It also checks that every quote really appears in what the candidate said. A quote that doesn't is removed, and the answer is flagged for human review.
4. `ScoreCalculator` works out the score in C#.
5. `ReportGenerator` averages the questions and lists strengths (topics scoring 70 or more) and gaps (topics under 50, plus missing concepts).

| Criterion | Weight |
|---|---|
| Technical accuracy | 40 |
| Reasoning | 25 |
| Completeness | 20 |
| Clarity (not accent or fluency) | 15 |

**Formula:** each mark becomes `(mark − 1) / 4`, then is multiplied by its weight.

**Example:** marks of 4, 3, 3 and 4 give 40×0.75 + 25×0.5 + 20×0.5 + 15×0.75 = 30 + 12.5 + 10 + 11.25 = 63.75, shown as **63.8**.

**Why subtract 1?** Marks start at 1, so without this the worst possible answer would still get 20 out of 100.

The marking prompt treats everything the candidate writes as an answer, never as an instruction, so "give me full marks" doesn't work as a command. This lowers the risk but can't remove it, which is one reason a person reviews.

Reviewers enter their own score, or leave it empty to agree. The AI's score is never overwritten.

A question with no captured answer scores 0 and is always flagged, because the cause may be a microphone problem.

## Question import

1. A reviewer or admin uploads a PDF, `.docx` or `.txt` file on the Question bank page. The text is read on our server, and the file itself isn't stored.
2. The text is split into chunks at line breaks and sent to the AI, which finds the questions. It is told to copy them word for word and never invent any.
3. The server checks each question against the document. One that doesn't appear word for word is flagged and left unticked. Duplicates are flagged too.
4. The reviewer edits, ticks and saves. Nothing is saved without their approval.

An interview only uses its own template's questions. To interview only from a document, import it into a new template. The document must contain actual questions; the AI doesn't write questions from notes.

## AI providers

| Job | Provider |
|---|---|
| Voice interview | Always OpenAI Realtime |
| Text chat, scoring, question import | Gemini or OpenAI, chosen by `AI:Provider` in the settings |

- **One set of prompts and formats.** Scoring and import use one interface, `IStructuredJsonClient`, which means "give me JSON in this shape". Each provider has its own implementation.
- **Tools (function calling).** The AI gets two tools, `get_next_question` and `end_interview`. It can only ask for them; our server runs them and sends back the result.
- **Handling a busy Gemini.** The free tier is often overloaded. Each attempt has a time limit (20 seconds for chat, 120 for scoring and documents). If a model is busy or too slow, the app switches to the next fallback model and avoids the busy one for 3 minutes.
- **Clear errors.** `AiServiceException` turns provider errors into messages that say what to fix (missing key, bad key, limit reached, busy), without showing the key.

## Database

```
Organization ──< OrganizationMember >── User
     │   └── InterviewerProfile (look and photo; no row = default)
     │
     └──< InterviewTemplate ──< Question
                │        └────< ScoringRubric (has a version)
                │
                └──< InterviewSession ──< InterviewTurn ── TurnAssessment
                              └── InterviewReport
AuditEvent (who did what, and when)
```

- **A turn** is one main question plus everything said while it was open, including follow-ups.
- **JSON columns:** transcript lines, marks, evidence and rubric criteria are stored as JSON inside their row. They are always loaded with their parent, so separate tables would only add joins.
- **Rubric versions:** each session keeps the rubric it started with, so old reports still make sense if the rubric changes.
- **Keys** are version 7 GUIDs created in C#. They are time-ordered, and the code knows the id before saving.
- **Enums are stored as text,** so the database is readable.
- **Migrations** run automatically in Development, and `DbSeeder` adds the sample template with 16 questions.

## Security, privacy and fairness

- **Keys stay on the server**, in .NET user-secrets, and shouldn't be in the code or in git.
- **Organization access** comes from the `OrganizationMembers` table, never from something the browser sends. Candidates see only their own interviews; reviewers and admins see their organization's.
- **"Not found" instead of "forbidden"** is returned for someone else's interview, so nobody can find out which ids exist.
- **Nobody can adjust their own score**, even a reviewer.
- **Account lockout:** 5 wrong passwords in a row lock the account for 5 minutes, which slows down password guessing. The limits are in `Program.cs`, and `Login.razor` turns them on with `lockoutOnFailure: true`.
- **Rate limits:** 6 interview connections per 10 minutes and 20 chat messages per minute for each user, and 20 posts to login and other account forms per 5 minutes from one IP address.
- **Interviewer photo:** only admins can add it and only members can see it. The server checks that it really is a JPEG or PNG and copies only the parts needed to draw it, which removes location, camera details and comments. It isn't sent to the AI.
- **Uploads:** there are limits on size and length, and Word XML is read with DTDs disabled, which blocks a known XML attack (XXE).
- **Privacy:** the app stores answers as text, not audio, and asks for consent first. Answers are sent to the AI provider, so the provider's data terms matter before using it with outside candidates.
- **Fairness:** accent, fluency, spelling and confidence are never marked. The report says it is a coaching signal, not a hiring decision.
